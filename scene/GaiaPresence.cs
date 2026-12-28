using SN = System.Numerics;

// A separate, static companion in the hall. This is only a visual presence: no transport, microphone or commands. Its
// placard says how the bridge to Gaia stands as the brain sees it (Link's "gaia"), and that it is unknown while no brain
// says so: never a state the window invents.
internal static class GaiaPresence
{
    // What the bridge may be, as the window holds it: the brain's four words, and unknown, which is the window's own.
    public static readonly string[] Bridges = ["unknown", "offline", "listening", "connected", "degraded"];

    // The built-in presence's placards, one per state and language.
    public static readonly string[] Labels = [.. Bridges.SelectMany(b => new[] { Label(b, "en"), Label(b, "fr") })];

    public static string Label(string bridge, string language) => Bridged("Gaia — disconnected", bridge, language);

    // A Gaia module's placard says she is disconnected, in either language and with either dash; the host shows the
    // bridge's state in its place. Three things that are not alike, and none of them says anything of Gaia herself:
    // unknown, no brain has said anything on the connection open now, or none is open; offline, the brain looked and no
    // agent on this computer listens to /asks to carry Delta's requests to her (brain/ask.go); and seen, from Seen, when
    // one was last there, which holds in both. Any other text of the module stays as it is.
    public static string Bridged(string text, string bridge, string language, string seen = "")
    {
        var french = text is "Gaia — non raccordée" or "Gaia - non raccordée";
        if (!(french || text is "Gaia — disconnected" or "Gaia - disconnected")) return text;
        var fr = french || language == "fr";
        return bridge switch
        {
            "listening" => fr ? "Gaia — relais à l'écoute" : "Gaia — relay listening",
            "connected" => fr ? "Gaia — raccordée" : "Gaia — connected",
            "degraded" => fr ? "Gaia — dégradée" : "Gaia — degraded",
            "offline" => (fr ? "Gaia — sans relais" : "Gaia — no relay") + (seen.Length == 0 ? "" : fr ? $", vu {seen}" : $", last seen {seen}"),
            _ => (fr ? "Gaia — état inconnu" : "Gaia — state unknown") + (seen.Length == 0 ? "" : fr ? $", relais vu {seen}" : $", relay seen {seen}"),
        };
    }

    // When an agent was last there, as the placard writes it: the time, with its day once that is not today's; "" when
    // none was seen (0) or the time is to come.
    public static string Seen(long unixSeconds, DateTimeOffset now, string language)
    {
        if (unixSeconds <= 0 || unixSeconds > now.ToUnixTimeSeconds() + 60) return "";
        var at = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToOffset(now.Offset);
        return at.Date == now.Date ? (language == "fr" ? $"à {at:HH:mm}" : $"{at:HH:mm}") : language == "fr" ? $"le {at:MM-dd} à {at:HH:mm}" : $"{at:MM-dd HH:mm}";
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
                ("fr", "Gaia — état inconnu"),
                ("en", "Gaia — state unknown"),
                ("fr", "Gaia — état inconnu"),
                ("en+fr", "Gaia — state unknown"),
                ("fr+en", "Gaia — état inconnu"),
            })
            {
                var change = Link.Parse($$"""{"language":"{{code}}"}""", out _);
                link.Apply(change!, 0);
                check(Label(link.Read(0).Gaia, Words.Language) == expected, $"Gaia's visible label follows {code} on the same scene link, and claims nothing the brain has not said");
            }

            check(Labels.Distinct().Count() == 10 && Bridges.All(b => Labels.Contains(Label(b, "en")) && Labels.Contains(Label(b, "fr"))), "the built-in presence has a placard for each state in each language");
            check(Bridged("Gaia - non raccordée", "offline", "fr") == "Gaia — sans relais" && Bridged("Gaia - disconnected", "offline", "en", "18:49") == "Gaia — no relay, last seen 18:49"
                && Bridged("Gaia — non raccordée", "offline", "fr", "à 18:49") == "Gaia — sans relais, vu à 18:49", "offline, the placard names the relay that is missing, and when one was last there");
            check(Bridged("Gaia - non raccordée", "unknown", "fr") == "Gaia — état inconnu" && Bridged("Gaia - disconnected", "unknown", "en", "18:49") == "Gaia — state unknown, relay seen 18:49"
                && Bridged("Gaia - non raccordée", "", "fr", "à 18:49") == "Gaia — état inconnu, relais vu à 18:49", "unknown, the placard says so, and never that the relay is missing");
            check(Bridged("Gaia — non raccordée", "listening", "fr", "à 18:49") == "Gaia — relais à l'écoute"
                && Bridged("Gaia - disconnected", "connected", "en") == "Gaia — connected" && Bridged("Gaia — disconnected", "degraded", "en") == "Gaia — degraded"
                && Bridged("v1.1 active", "connected", "fr") == "v1.1 active", "the placard says the bridge's state, and only the placard");
            // An L two pixels wide, three high, then its foot: two rectangles that cover it once.
            var ell = new byte[4 * 4 * 4];
            foreach (var (x, y) in new[] { (0, 0), (1, 0), (0, 1), (1, 1), (0, 2), (1, 2), (0, 3), (1, 3), (2, 3) }) ell[(((y * 4) + x) * 4) + 3] = 255;
            check(Lettering.Covered(ell, 4, 4).SequenceEqual([(0, 0, 2, 3), (0, 3, 3, 4)]), "a letter's pixels are covered once, in few rectangles");
            // A short text as wide as "Revert to v1.0" was, within a row's height.
            List<Vertex> letters = [];
            Letter(letters, "Revert to v1.0", default, 0.86f, new Finish(new(1f), Material.Matte), height: 0.07f);
            check(letters.Count is > 0 and < 12000 && letters.All(v => MathF.Abs(v.Pos.Y) <= 0.0351f && MathF.Abs(v.Pos.X) <= 0.431f), $"a label keeps within its height as within its width ({letters.Count / 3} triangles)");
            var evening = new DateTimeOffset(2026, 12, 27, 19, 0, 0, TimeSpan.FromHours(-5));
            check(Seen(evening.AddMinutes(-11).ToUnixTimeSeconds(), evening, "en") == "18:49" && Seen(evening.AddMinutes(-11).ToUnixTimeSeconds(), evening, "fr") == "à 18:49"
                && Seen(evening.AddDays(-1).ToUnixTimeSeconds(), evening, "en") == "12-26 19:00" && Seen(evening.AddDays(-1).ToUnixTimeSeconds(), evening, "fr") == "le 12-26 à 19:00"
                && Seen(0, evening, "fr") == "" && Seen(evening.AddHours(1).ToUnixTimeSeconds(), evening, "en") == "", "the relay's last moment: its time, its day when not today's, nothing when none was seen");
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
            throw new ArgumentException("Gaia's placard must be one of the localized labels.", nameof(status));
        }

        List<Vertex> vertices = [];
        var violet = new Finish(new(0.48f, 0.23f, 0.78f), Material.Enamel);
        var pale = new Finish(new(0.82f, 0.72f, 0.98f), Material.Matte);
        var dark = new Finish(new(0.055f, 0.045f, 0.08f), Material.Matte);
        const float x = 0.88f, z = 0.16f;

        // A small grounded totem beside Delta, clear of the robot and the shelf controls. Nothing pulses or glows:
        // violet identifies Gaia; the grey marker and the words below say how the bridge stands.
        Boxes.Add(vertices, new(x, 0.035f, z), new(0.48f, 0.07f, 0.34f), dark);
        Boxes.Add(vertices, new(x, 0.09f, z), new(0.36f, 0.04f, 0.25f), violet);
        Boxes.Add(vertices, new(x, 0.37f, z), new(0.12f, 0.54f, 0.12f), dark);
        Boxes.Add(vertices, new(x, 0.70f, z), new(0.30f, 0.40f, 0.17f), violet);
        Boxes.Add(vertices, new(x, 0.70f, z + 0.09f), new(0.25f, 0.34f, 0.015f), dark);
        Letter(vertices, "G", new(x, 0.72f, z + 0.103f), 0.19f, pale);
        Boxes.Add(vertices, new(x, 0.56f, z + 0.105f), new(0.04f, 0.014f, 0.008f), new SN.Vector3(0.40f));

        Boxes.Add(vertices, new(x, 0.27f, z + 0.16f), new(0.86f, 0.12f, 0.025f), dark);
        Letter(vertices, status, new(x, 0.27f, z + 0.177f), 0.78f, pale, up: 0.06f - Lettering.Margin, down: 0.06f - Lettering.Margin, levelled: true);
        return vertices.ToArray();
    }

    // Reuse the scene's existing Unicode font rasterizer. Covered pixels become flat rectangles a millimetre before
    // centre, so the label is part of the 3D object, depth tested in the existing pipeline, without another texture or
    // UI card. No higher than height, its line's own, nor its ink beyond up and down, when those are given: a short text
    // then stays within its plate (Lettering). size: the raster's letter size.
    internal static void Letter(List<Vertex> vertices, string text, SN.Vector3 centre, float width, Finish finish, int size = 40,
        float height = float.PositiveInfinity, float up = float.PositiveInfinity, float down = float.PositiveInfinity, bool levelled = false) =>
        Letter(vertices, Lettering.Quads(text, centre, width, size, height, up, down, levelled), finish);

    internal static void Letter(List<Vertex> vertices, List<Lettering.Quad>? quads, Finish finish)
    {
        foreach (var quad in quads ?? throw new InvalidOperationException("A label could not be rasterized."))
        {
            // Lit evenly, as if leaning back a little so that the key light from above reaches a sign that faces away from
            // it: an edge of (0, 0, 1, 1) is far from every edge, so the Low shader leans no normal. As boxes, each
            // row of pixels had rounded edges of its own, a pixel wide at least, and the letters came out in stripes.
            Vertex At(SN.Vector3 p) => new(p, Leaning, finish.Color, finish.Material, SN.Vector3.UnitX, new(0f, 0f, 1f, 1f));
            var (a, b, c, d) = (At(quad.A), At(quad.B), At(quad.C), At(quad.D));
            vertices.AddRange([a, b, c, a, c, d]);
        }
    }

    private static readonly SN.Vector3 Leaning = SN.Vector3.Normalize(new(0f, 0.6f, 1f));
}
