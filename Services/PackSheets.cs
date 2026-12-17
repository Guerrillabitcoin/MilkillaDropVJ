using MilkillaDropVJ.Models;

namespace MilkillaDropVJ.Services;

/// <summary>
/// t127: una hoja por pack («Guerrilla Pack - Nombre.milk»), de 32 presets: primero los del pack y, hasta llenar, los de
/// packs que le van bien (en otro color de grupo). Sin versiones SENS y sin repetir. Van al cajón de packs (ArchivedSheets).
/// Cada pack se crea una sola vez: si borras su hoja no vuelve sola.
/// </summary>
public static class PackSheets
{
    public const string MomentosPack = "*momentos";
    private const int MinPack = 4;
    private const string FillColor = "turquesa";

    /// <summary>Con qué packs se completa cada uno, por orden.</summary>
    private static readonly Dictionary<string, string[]> Friends = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Acid"] = new[] { "Psy", "Visionary", "Trip" },
        ["Analog"] = new[] { "Signal", "Lab", "Void" },
        ["Backrooms"] = new[] { "Liminal", "Void", "Signal" },
        ["BICH"] = new[] { "Eyes", "Genesis", "Dystopia" },
        ["Bio"] = new[] { "Xeno", "Genesis", "Shaman" },
        ["Cosmos"] = new[] { "Stars", "Perpetual", "Visionary" },
        ["Crossfade"] = new[] { "Visions", "Void", "Mix" },
        ["Cyborg"] = new[] { "Industrial", "Dystopia", "Signal" },
        ["Dystopia"] = new[] { "Mega", "Industrial", "Cyborg" },
        ["Ethereal"] = new[] { "Stars", "Visionary", "Spells" },
        ["Eyes"] = new[] { "Visionary", "BICH", "Xeno" },
        ["Fire"] = new[] { "Shaman", "Warriors", "Spells" },
        ["Genesis"] = new[] { "Bio", "Lab", "Spectra" },
        ["Industrial"] = new[] { "Cyborg", "Mega", "Dystopia" },
        ["Lab"] = new[] { "Signal", "Genesis", "Analog" },
        ["Legion"] = new[] { "Warriors", "Fire", "Spells" },
        ["Liminal"] = new[] { "Backrooms", "Void", "Silhouettes" },
        ["Mega"] = new[] { "Dystopia", "Industrial", "Cyborg" },
        ["Mix"] = new[] { "Visions", "Crossfade", "Psy" },
        ["Perpetual"] = new[] { "Cosmos", "Visions", "Dystopia" },
        ["Psy"] = new[] { "Acid", "Trip", "Visions" },
        ["Shaman"] = new[] { "Spells", "Bio", "Fire" },
        ["Signal"] = new[] { "Analog", "Lab", "Void" },
        ["Silhouettes"] = new[] { "Liminal", "Eyes", "Void" },
        ["Sovereign"] = new[] { "Void", "Analog", "Industrial" },
        ["Spectra"] = new[] { "Genesis", "Visions", "Ethereal" },
        ["Spells"] = new[] { "Shaman", "Ethereal", "Fire" },
        ["Stars"] = new[] { "Cosmos", "Ethereal", "Perpetual" },
        ["Trip"] = new[] { "Psy", "Acid", "Visionary" },
        ["Visionary"] = new[] { "Visions", "Acid", "Eyes" },
        ["Visions"] = new[] { "Visionary", "Perpetual", "Psy" },
        ["Void"] = new[] { "Liminal", "Backrooms", "Crossfade" },
        ["Warriors"] = new[] { "Legion", "Fire", "Dystopia" },
        ["Xeno"] = new[] { "Bio", "Eyes", "Dystopia" }
    };

    /// <summary>Nombre sin carpeta, extensión ni «Guerrilla».</summary>
    public static string Bare(string key)
    {
        var n = key.Replace('\\', '/').Split('/')[^1];
        if (n.EndsWith(".milk", StringComparison.OrdinalIgnoreCase)) n = n[..^5];
        return n.StartsWith("Guerrilla ", StringComparison.OrdinalIgnoreCase) ? n[10..] : n;
    }

    public static string PackOf(string key)
    {
        var n = Bare(key);
        var i = n.IndexOf(" - ", StringComparison.Ordinal);
        return i > 0 ? n[..i] : "";
    }

    /// <summary>Mismo dibujo con otra variante (Kaleido Gold, Mirror Ruby…): comparten las dos primeras palabras o una empieza por la otra.</summary>
    public static bool SameDrawing(string keyA, string keyB)
    {
        static string Title(string k) { var n = Bare(k); var i = n.IndexOf(" - ", StringComparison.Ordinal); return i > 0 ? n[(i + 3)..] : n; }
        if (!PackOf(keyA).Equals(PackOf(keyB), StringComparison.OrdinalIgnoreCase)) return false;
        var a = Title(keyA);
        var b = Title(keyB);
        if (a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase)) return true;
        var wa = a.Split(' ');
        var wb = b.Split(' ');
        return wa.Length > 1 && wb.Length > 1 && wa[0].Equals(wb[0], StringComparison.OrdinalIgnoreCase) && wa[1].Equals(wb[1], StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsOwn(string? key) =>
        (key ?? "").Replace('\\', '/').Split('/')[^1].StartsWith("Guerrilla", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// t130: solo hojas Guerrilla. Saca las hojas sin ningún preset propio y quita los ajenos sueltos de las demás.
    /// Devuelve las hojas tal como estaban, para guardarlas fuera. Las vacías no se tocan.
    /// </summary>
    public static List<PlaylistSheet> TakeForeign(PlaylistSheetsState s)
    {
        var res = new List<PlaylistSheet>();
        static bool Milk(string? k) => !string.IsNullOrWhiteSpace(k);
        static bool AllForeign(PlaylistSheet sh) => sh.Slots.Any(Milk) && !sh.Slots.Any(k => Milk(k) && IsOwn(k));
        foreach (var sh in s.ArchivedSheets.Where(AllForeign).ToList()) { res.Add(sh); s.ArchivedSheets.Remove(sh); }
        for (var i = 0; i < s.Sheets.Count; i++)
        {
            if (!AllForeign(s.Sheets[i])) continue;
            res.Add(s.Sheets[i]);
            var next = s.ArchivedSheets.FirstOrDefault(a => a.Pack is not null && a.Pack != MomentosPack);
            if (next is not null) s.ArchivedSheets.Remove(next);
            var old = s.Sheets[i].Id;
            s.Sheets[i] = next ?? new PlaylistSheet { Name = "Hoja " + (i + 1) };
            if (s.ActiveSheetId == old) s.ActiveSheetId = s.Sheets[i].Id;
        }
        foreach (var sh in s.Sheets.Concat(s.ArchivedSheets))
        {
            if (!sh.Slots.Any(k => Milk(k) && !IsOwn(k))) continue;
            res.Add(new PlaylistSheet { Name = sh.Name + " (copia)", Pack = sh.Pack, Slots = sh.Slots.ToList(), Colors = sh.Colors.ToList() });
            for (var i = 0; i < sh.Slots.Count; i++)
                if (Milk(sh.Slots[i]) && !IsOwn(sh.Slots[i])) { sh.Slots[i] = null; if (i < sh.Colors.Count) sh.Colors[i] = null; }
        }
        s.RotationQueue.RemoveAll(k => !IsOwn(k));
        if (s.RotationIndex >= s.RotationQueue.Count) s.RotationIndex = s.RotationQueue.Count - 1;
        return res;
    }

    /// <summary>Crea las hojas de los packs que aún no la han tenido. Devuelve cuántas.</summary>
    public static int MakeMissing(PlaylistSheetsState s, IEnumerable<string> libraryKeys)
    {
        var packs = libraryKeys
            .Where(k => IsOwn(k) && !Bare(k).EndsWith(" SENS", StringComparison.OrdinalIgnoreCase) && PackOf(k).Length > 0)
            .GroupBy(PackOf, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(Bare, StringComparer.OrdinalIgnoreCase).ToList(),
                StringComparer.OrdinalIgnoreCase);
        var made = 0;
        foreach (var (pack, own) in packs.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (own.Count < MinPack || s.PacksMade.Contains(pack, StringComparer.OrdinalIgnoreCase)) continue;
            var sheet = new PlaylistSheet { Name = pack, Pack = pack };
            var n = 0;
            foreach (var k in own.Take(PlaylistSheet.MilkSlots)) sheet.Slots[n++] = k;
            foreach (var k in Fill(packs, pack, own, PlaylistSheet.MilkSlots - n))
            {
                sheet.Slots[n] = k;
                sheet.Colors[n++] = FillColor;
            }
            s.ArchivedSheets.Add(sheet);
            s.PacksMade.Add(pack);
            made++;
        }
        return made;
    }

    /// <summary>Un preset de cada pack amigo por turno; primero dibujos distintos y, si faltan, sus variantes.</summary>
    private static List<string> Fill(Dictionary<string, List<string>> packs, string pack, List<string> own, int want)
    {
        var res = new List<string>();
        var names = Friends.TryGetValue(pack, out var f) ? f.ToList() : new List<string>();
        names.AddRange(packs.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).Where(k => !names.Contains(k, StringComparer.OrdinalIgnoreCase)));
        names.RemoveAll(k => k.Equals(pack, StringComparison.OrdinalIgnoreCase) || !packs.ContainsKey(k));
        for (var start = 0; start < names.Count && res.Count < want; start += 3)
        {
            var group = names.Skip(start).Take(3).ToList();
            foreach (var variants in new[] { false, true })
            {
                var queues = group.Select(g => new Queue<string>(packs[g].Where(k => !res.Contains(k)))).ToList();
                while (res.Count < want && queues.Any(q => q.Count > 0))
                    foreach (var q in queues)
                    {
                        while (q.Count > 0)
                        {
                            var k = q.Dequeue();
                            if (!variants && res.Any(r => SameDrawing(r, k))) continue;
                            if (res.Count < want) res.Add(k);
                            break;
                        }
                    }
            }
        }
        return res;
    }
}
