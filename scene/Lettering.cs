using Delta.SceneModules;
using SN = System.Numerics;

// A label's letters as the scene draws them: flat rectangles facing +Z, read left to right along +X, in the frame of what
// they are written on. No device, so that widget-tests measures the very corners the window draws.
internal static class Lettering
{
    // What a label keeps clear of its plate's upper and lower edges.
    public const float Margin = 0.003f;

    // How far over the middle a levelled label stands, where there is room: letters are a few millimetres before their
    // plate, and the eye looks down on them.
    private const float Rise = 0.002f;

    // A rectangle's corners, counter-clockwise seen from +Z: lower left, lower right, upper right, upper left.
    public readonly record struct Quad(SN.Vector3 A, SN.Vector3 B, SN.Vector3 C, SN.Vector3 D);

    // The scene's own font (Splash.Text) at size, as wide as width, its line no higher than height, and its ink no
    // further than up above centre and down below it: a line's box says little of where its letters are, which sit low in
    // it, and reach its foot when one of them has a tail. Levelled, the ink is midway between the two, wherever that
    // puts its line: for one line alone on its plate. Null without a raster of the text (Splash.Text).
    public static List<Quad>? Quads(string text, SN.Vector3 centre, float width, int size = 40, float height = float.PositiveInfinity,
        float up = float.PositiveInfinity, float down = float.PositiveInfinity, bool levelled = false)
    {
        var rgba = Splash.Text(text, size, out var w, out var h, true);
        if (rgba is null || w == 0 || h == 0) return null;
        var runs = Covered(rgba, w, h);
        var (pixel, lift) = (MathF.Min(width / w, height / h), 0f);
        if (runs.Count > 0)
        {
            var above = (h * 0.5f) - runs.Min(r => r.Top);
            var below = runs.Max(r => r.Bottom) - (h * 0.5f);
            if (levelled && float.IsFinite(up + down))
            {
                pixel = MathF.Min(pixel, (up + down) / (above + below));
                lift = (((up - down) - ((above - below) * pixel)) / 2) + MathF.Min(Rise, ((up + down) - ((above + below) * pixel)) / 2);
                (above, below) = (0f, 0f);
            }

            if (above > 0f) pixel = MathF.Min(pixel, up / above);
            if (below > 0f) pixel = MathF.Min(pixel, down / below);
        }

        List<Quad> quads = new(runs.Count);
        foreach (var (left, top, right, bottom) in runs)
        {
            SN.Vector3 At(int x, int y) => centre + new SN.Vector3((x - (w * 0.5f)) * pixel, (((h * 0.5f) - y) * pixel) + lift, 0.001f);
            quads.Add(new(At(left, bottom), At(right, bottom), At(right, top), At(left, top)));
        }

        return quads;
    }

    // How far above and below its centre a label's ink may go: within the plate it is written on, the nearest box whose
    // front face is just behind it, and at most half way to another line of its column. Infinite without either.
    public static (float Up, float Down) Room(SN.Vector3 centre, float width, IEnumerable<(SN.Vector3 Centre, SN.Vector3 Size)> boxes,
        IEnumerable<(SN.Vector3 Centre, float Width)> lines)
    {
        var (up, down) = (float.PositiveInfinity, float.PositiveInfinity);
        var nearest = float.NegativeInfinity;
        foreach (var (at, size) in boxes)
        {
            var face = at.Z + (size.Z / 2);
            if (face > centre.Z + 0.001f || face < centre.Z - 0.02f || face <= nearest
                || MathF.Abs(centre.X - at.X) > size.X / 2 || MathF.Abs(centre.Y - at.Y) >= (size.Y / 2) - Margin) continue;
            nearest = face;
            up = at.Y + (size.Y / 2) - Margin - centre.Y;
            down = centre.Y - at.Y + (size.Y / 2) - Margin;
        }

        foreach (var (at, wide) in lines)
        {
            var apart = at.Y - centre.Y;
            if (apart == 0f || MathF.Abs(at.Z - centre.Z) > 0.02f || MathF.Abs(at.X - centre.X) >= (width + wide) / 2) continue;
            if (apart > 0f) up = MathF.Min(up, apart / 2);
            else down = MathF.Min(down, -apart / 2);
        }

        return (up, down);
    }

    // A widget's label, among its own boxes and lines.
    public static List<Quad>? Label(WidgetInstance instance, TextPiece text)
    {
        var (up, down) = Room(text.Centre, text.Width, instance.Boxes.Select(b => (b.Centre, b.Size)), instance.Text.Select(t => (t.Centre, t.Width)));
        return Quads(text.Text, text.Centre, text.Width, up: up, down: down);
    }

    // The raster's covered pixels as rectangles: each row's runs, one that goes on alike in the rows below taken once.
    internal static List<(int Left, int Top, int Right, int Bottom)> Covered(byte[] rgba, int w, int h)
    {
        var done = new List<(int, int, int, int)>();
        var open = new Dictionary<(int Left, int Right), int>(); // the runs of the row above, and the row each began at
        for (var row = 0; row <= h; row++)
        {
            var runs = new Dictionary<(int Left, int Right), int>();
            for (var col = 0; row < h && col < w; col++)
            {
                if (rgba[(((row * w) + col) * 4) + 3] < 96) continue;
                var start = col;
                while (col < w && rgba[(((row * w) + col) * 4) + 3] >= 96) col++;
                runs[(start, col)] = open.TryGetValue((start, col), out var top) ? top : row;
            }

            foreach (var (run, top) in open)
            {
                if (!runs.ContainsKey(run)) done.Add((run.Left, top, run.Right, row));
            }

            open = runs;
        }

        return done;
    }
}
