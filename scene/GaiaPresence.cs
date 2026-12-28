using SN = System.Numerics;

// A separate, static companion in the hall. This is only a visual presence: no transport, microphone or commands. Its
// placard says how the bridge to Gaia stands as the brain sees it (Link's "gaia"), never a state the window invents.
internal static class GaiaPresence
{
    public static readonly string[] Labels = ["Gaia — disconnected", "Gaia — non raccordée"];

    public static string Status => Words.Say(Labels[0], Labels[1]);

    // A Gaia module's placard says she is disconnected, in either language and with either dash; the host shows the
    // bridge's state in its place. Offline is only what the brain measures: no agent on this computer listens to /asks to
    // carry Delta's requests to her (brain/ask.go), which says nothing of Gaia herself, so the placard names the relay,
    // and since when it is gone once one was there (since, from Since). Any other text of the module stays as it is.
    public static string Bridged(string text, string bridge, string language, string since = "")
    {
        var french = text is "Gaia — non raccordée" or "Gaia - non raccordée";
        if (!(french || text is "Gaia — disconnected" or "Gaia - disconnected")) return text;
        var fr = french || language == "fr";
        return bridge switch
        {
            "listening" => fr ? "Gaia — relais à l'écoute" : "Gaia — relay listening",
            "connected" => fr ? "Gaia — raccordée" : "Gaia — connected",
            "offline" when since.Length > 0 => fr ? $"Gaia — sans relais depuis {since}" : $"Gaia — no relay since {since}",
            "offline" => fr ? "Gaia — sans relais" : "Gaia — no relay",
            _ => fr ? "Gaia — dégradée" : "Gaia — degraded",
        };
    }

    // When the bridge was last held, as the placard writes it: the time, with its day once that is not today's; "" when
    // the brain never saw one (0) or gives a time to come.
    public static string Since(long unixSeconds, DateTimeOffset now)
    {
        if (unixSeconds <= 0 || unixSeconds > now.ToUnixTimeSeconds() + 60) return "";
        var at = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToOffset(now.Offset);
        return at.Date == now.Date ? $"{at:HH:mm}" : $"{at:MM-dd HH:mm}";
    }

    public static void SelfTest(Action<bool, string> check)
    {
        var setting = Words.Setting;
        var language = Words.Language;
        var link = new Link(() => 0);
        try
        {
            foreach (var (code, expected) in new[]
            {
                ("fr", "Gaia — non raccordée"),
                ("en", "Gaia — disconnected"),
                ("fr", "Gaia — non raccordée"),
                ("en+fr", "Gaia — disconnected"),
                ("fr+en", "Gaia — non raccordée"),
            })
            {
                var change = Link.Parse($$"""{"language":"{{code}}"}""", out _);
                link.Apply(change!, 0);
                check(Status == expected, $"Gaia's visible label follows {code} on the same scene link");
                check(Labels.Contains(Status), $"Gaia has a prepared placard for {code}");
            }

            check(Bridged("Gaia - non raccordée", "offline", "fr") == "Gaia — sans relais" && Bridged("Gaia - disconnected", "offline", "en", "18:49") == "Gaia — no relay since 18:49"
                && Bridged("Gaia — non raccordée", "offline", "fr", "18:49") == "Gaia — sans relais depuis 18:49", "offline, the placard names the relay that is missing, and since when");
            check(Bridged("Gaia — non raccordée", "listening", "fr", "18:49") == "Gaia — relais à l'écoute"
                && Bridged("Gaia - disconnected", "connected", "en") == "Gaia — connected" && Bridged("Gaia — disconnected", "degraded", "en") == "Gaia — degraded"
                && Bridged("v1.1 active", "connected", "fr") == "v1.1 active", "the placard says the bridge's state, and only the placard");
            // An L two pixels wide, three high, then its foot: two rectangles that cover it once.
            var ell = new byte[4 * 4 * 4];
            foreach (var (x, y) in new[] { (0, 0), (1, 0), (0, 1), (1, 1), (0, 2), (1, 2), (0, 3), (1, 3), (2, 3) }) ell[(((y * 4) + x) * 4) + 3] = 255;
            check(Covered(ell, 4, 4).SequenceEqual([(0, 0, 2, 3), (0, 3, 3, 4)]), "a letter's pixels are covered once, in few rectangles");
            // A short text as wide as "Revert to v1.0" was, within a row's height.
            List<Vertex> letters = [];
            Letter(letters, "Revert to v1.0", default, 0.86f, new Finish(new(1f), Material.Matte), height: 0.07f);
            check(letters.Count is > 0 and < 12000 && letters.All(v => MathF.Abs(v.Pos.Y) <= 0.0351f && MathF.Abs(v.Pos.X) <= 0.431f), $"a label keeps within its height as within its width ({letters.Count / 3} triangles)");
            var evening = new DateTimeOffset(2026, 12, 27, 19, 0, 0, TimeSpan.FromHours(-5));
            check(Since(evening.AddMinutes(-11).ToUnixTimeSeconds(), evening) == "18:49" && Since(evening.AddDays(-1).ToUnixTimeSeconds(), evening) == "12-26 19:00"
                && Since(0, evening) == "" && Since(evening.AddHours(1).ToUnixTimeSeconds(), evening) == "", "the relay's last moment: its time, its day when not today's, nothing when unknown");
        }
        finally
        {
            Words.Speak(setting);
            Words.Language = language;
        }
    }

    public static Vertex[] Build(string status)
    {
        if (!Labels.Contains(status))
        {
            throw new ArgumentException("Gaia's placard must be one of the localized offline labels.", nameof(status));
        }

        List<Vertex> vertices = [];
        var violet = new Finish(new(0.48f, 0.23f, 0.78f), Material.Enamel);
        var pale = new Finish(new(0.82f, 0.72f, 0.98f), Material.Matte);
        var dark = new Finish(new(0.055f, 0.045f, 0.08f), Material.Matte);
        const float x = 0.88f, z = 0.16f;

        // A small grounded totem beside Delta, clear of the robot and the shelf controls. Nothing pulses or glows:
        // violet identifies Gaia; the grey marker and the words below explicitly say that she is not connected.
        Boxes.Add(vertices, new(x, 0.035f, z), new(0.48f, 0.07f, 0.34f), dark);
        Boxes.Add(vertices, new(x, 0.09f, z), new(0.36f, 0.04f, 0.25f), violet);
        Boxes.Add(vertices, new(x, 0.37f, z), new(0.12f, 0.54f, 0.12f), dark);
        Boxes.Add(vertices, new(x, 0.70f, z), new(0.30f, 0.40f, 0.17f), violet);
        Boxes.Add(vertices, new(x, 0.70f, z + 0.09f), new(0.25f, 0.34f, 0.015f), dark);
        Letter(vertices, "G", new(x, 0.72f, z + 0.103f), 0.19f, pale);
        Boxes.Add(vertices, new(x, 0.56f, z + 0.105f), new(0.04f, 0.014f, 0.008f), new SN.Vector3(0.40f));

        Boxes.Add(vertices, new(x, 0.27f, z + 0.16f), new(0.86f, 0.12f, 0.025f), dark);
        Letter(vertices, status, new(x, 0.27f, z + 0.177f), 0.78f, pale);
        return vertices.ToArray();
    }

    // Reuse the scene's existing Unicode font rasterizer. Covered pixels become flat rectangles a millimetre before
    // centre, so the label is part of the 3D object, depth tested in the existing pipeline, without another texture or
    // UI card. No higher than height, its line's own, when that is given: a short text then stays within its plate.
    // size: the raster's letter size.
    internal static void Letter(List<Vertex> vertices, string text, SN.Vector3 centre, float width, Finish finish, int size = 40, float height = float.PositiveInfinity)
    {
        var rgba = Splash.Text(text, size, out var w, out var h, true);
        if (rgba is null || w == 0 || h == 0)
        {
            throw new InvalidOperationException("Gaia's offline label could not be rasterized.");
        }

        var pixel = MathF.Min(width / w, height / h);
        foreach (var (left, top, right, bottom) in Covered(rgba, w, h))
        {
            // Lit evenly, as if leaning back a little so that the key light from above reaches a sign that faces away from
            // it: an edge of (0, 0, 1, 1) is far from every edge, so the Low shader leans no normal. As boxes, each
            // row of pixels had rounded edges of its own, a pixel wide at least, and the letters came out in stripes.
            Vertex At(int x, int y) => new(centre + new SN.Vector3((x - (w * 0.5f)) * pixel, ((h * 0.5f) - y) * pixel, 0.001f),
                Leaning, finish.Color, finish.Material, SN.Vector3.UnitX, new(0f, 0f, 1f, 1f));
            var (a, b, c, d) = (At(left, bottom), At(right, bottom), At(right, top), At(left, top));
            vertices.AddRange([a, b, c, a, c, d]);
        }
    }

    private static readonly SN.Vector3 Leaning = SN.Vector3.Normalize(new(0f, 0.6f, 1f));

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
