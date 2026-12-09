// Device details for non-UniFi equipment from the NetBox community device-type library (github.com/netbox-community/devicetype-library,
// CC0 public domain): rack height, every port and its type, power draw and weight for about 5,000 models from
// about 500 makers. UniFi gear has techspecs.ui.com (TechSpecs.cs); this covers the rest (Dell, HPE, Cisco, APC, Fortinet, Synology…).
// Only GitHub's API and raw.githubusercontent.com for that one project are asked, only with GET, with maker and file names checked
// against GitHub's own listing first, so a request can never send the server anywhere else. Answers are kept for a week.
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

sealed class DeviceLibrary(Db db)
{
    public const string Repo = "netbox-community/devicetype-library";
    public const string Home = "https://github.com/" + Repo;
    const string Api = "https://api.github.com/repos/" + Repo + "/contents/";
    const string Raw = "https://raw.githubusercontent.com/" + Repo + "/master/";
    static readonly TimeSpan Keep = TimeSpan.FromDays(7);
    static readonly SemaphoreSlim Gate = new(2);

    /* ---------- GitHub, read-only and cached ---------- */
    async Task<string?> Get(string url, string cacheKey, CancellationToken ct)
    {
        if (db.Setting(cacheKey) is { } kept && JsonNode.Parse(kept) is JsonObject k && DateTimeOffset.TryParse(k["at"]?.ToString(), out var at)
            && DateTimeOffset.UtcNow - at < Keep)
            return k["body"]?.ToString();
        await Gate.WaitAsync(ct);
        try
        {
            using var hc = ReadOnlyHandler.Client(false, followRedirects: true);
            hc.Timeout = TimeSpan.FromSeconds(20);
            hc.MaxResponseContentBufferSize = 4_000_000;
            hc.DefaultRequestHeaders.UserAgent.ParseAdd("CommsAtlas/1 (+network documentation; device library lookup)");
            hc.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            using var res = await hc.GetAsync(url, ct);
            if (res.StatusCode == System.Net.HttpStatusCode.NotFound) { Store(cacheKey, null); return null; }
            if ((int)res.StatusCode is 403 or 429)
                throw new ConnectorException("GitHub is limiting how often the device library can be read from this server. Try again in an hour.");
            if (!res.IsSuccessStatusCode) throw new ConnectorException("GitHub answered HTTP " + (int)res.StatusCode + ".");
            var body = await res.Content.ReadAsStringAsync(ct);
            Store(cacheKey, body);
            return body;
        }
        finally { Gate.Release(); }
    }
    void Store(string key, string? body) =>
        db.SetSetting(key, new JsonObject { ["at"] = DateTimeOffset.UtcNow.ToString("o"), ["body"] = body }.ToJsonString());

    async Task<List<string>> Listing(string path, string cacheKey, bool dirs, CancellationToken ct)
    {
        var body = await Get(Api + path, cacheKey, ct);
        if (body is null || JsonNode.Parse(body) is not JsonArray a) return [];
        return a.OfType<JsonObject>().Where(x => (x["type"]?.ToString() == "dir") == dirs).Select(x => x["name"]?.ToString() ?? "").Where(x => x.Length > 0).ToList();
    }
    static string Seg(string s) => Uri.EscapeDataString(s);

    /** Every maker in the library. */
    public Task<List<string>> Makers(CancellationToken ct) => Listing("device-types", "devlib:makers", true, ct);

    /** A maker's models: the YAML file and a readable name. Null when the library has no such maker. */
    public async Task<List<(string File, string Name)>?> Models(string maker, CancellationToken ct)
    {
        if (!(await Makers(ct)).Contains(maker)) return null;
        return (await Listing("device-types/" + Seg(maker), "devlib:models:" + maker, false, ct))
            .Where(f => f.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
            .Select(f => (f, Regex.Replace(f, @"\.ya?ml$", "", RegexOptions.IgnoreCase).Replace('-', ' ').Replace('_', ' '))).ToList();
    }

    /** One model's details, ready for Build a device. Null when the maker or file is not in the library. */
    public async Task<JsonObject?> Device(string maker, string file, CancellationToken ct)
    {
        var models = await Models(maker, ct);
        if (models is null || !models.Any(m => m.File == file)) return null;
        var yaml = await Get(Raw + "device-types/" + Seg(maker) + "/" + Seg(file), "devlib:dev:" + maker + "/" + file, ct);
        if (yaml is null) return null;
        return Convert(Yaml(yaml), maker, file);
    }

    /* ---------- the library's YAML (a small, regular subset: top-level values and lists of flat items) ---------- */
    public sealed record Doc(Dictionary<string, string> Top, Dictionary<string, List<Dictionary<string, string>>> Lists);

    public static Doc Yaml(string text)
    {
        var top = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lists = new Dictionary<string, List<Dictionary<string, string>>>(StringComparer.OrdinalIgnoreCase);
        string? list = null; Dictionary<string, string>? item = null; var block = false;
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            if (raw.Trim().Length == 0 || raw.TrimStart().StartsWith('#') || raw.StartsWith("---")) continue;
            var indent = raw.Length - raw.TrimStart().Length;
            var line = raw.Trim();
            if (block && indent > 0) continue;         // the body of a "comments: |" block
            block = false;
            if (indent == 0)
            {
                item = null; list = null;
                var m = Regex.Match(line, @"^([A-Za-z0-9_\-]+):\s*(.*)$");
                if (!m.Success) continue;
                var (k, v) = (m.Groups[1].Value, m.Groups[2].Value);
                if (v is "|" or ">" or "|-" or ">-") { block = true; continue; }
                if (v.Length == 0) { list = k; lists[k] = []; continue; }
                top[k] = Unquote(v);
                continue;
            }
            if (list is null) continue;
            if (line.StartsWith("- ")) { item = new(StringComparer.OrdinalIgnoreCase); lists[list].Add(item); line = line[2..].Trim(); }
            if (item is null) continue;
            var kv = Regex.Match(line, @"^([A-Za-z0-9_\-]+):\s*(.*)$");
            if (kv.Success && kv.Groups[2].Value is not ("|" or ">")) item[kv.Groups[1].Value] = Unquote(kv.Groups[2].Value);
        }
        return new Doc(top, lists);
    }
    static string Unquote(string v)
    {
        v = v.Trim();
        if (v.Length >= 2 && (v[0] == '\'' || v[0] == '"') && v[^1] == v[0]) return v[1..^1].Replace("''", "'");
        var hash = v.IndexOf(" #", StringComparison.Ordinal);
        return hash >= 0 ? v[..hash].Trim() : v;
    }

    /* ---------- into CommsAtlas: port rows, height, power, weight, photos ---------- */
    /** The CommsAtlas port type for a NetBox interface or port type, or null to leave it out (virtual, wireless, LAG…). */
    public static string? PortType(string t)
    {
        t = t.ToLowerInvariant();
        if (t is "virtual" or "lag" or "bridge" or "other" or "splice" || t.StartsWith("ieee802.11") || t.StartsWith("ieee802.15") || t.Contains("lte") || t.Contains("gsm") || t.Contains("cdma")) return null;
        if (t.Contains("qsfp") || t.Contains("osfp") || t.Contains("cfp")) return "QSFP";
        if (t.Contains("sfp28") || t.Contains("sfp56") || t.Contains("dsfp")) return "SFP28";
        if (t.Contains("sfpp") || t.Contains("xfp") || t.Contains("x2")) return "SFP+";
        if (t.Contains("sfp") || t.Contains("gbic")) return "SFP";
        if (t.StartsWith("lc")) return "LC";
        if (t.StartsWith("sc")) return "SC";
        if (t.StartsWith("st")) return "ST";
        if (t.StartsWith("fc")) return "FC";
        if (t.StartsWith("mpo") || t.StartsWith("mtp")) return "MTP";
        if (t is "bnc" or "f" or "n" or "smb" or "sma" or "tnc" || t.StartsWith("coax")) return "Coax";
        if (t is "110-punch" or "lsa") return "Krone";
        if (t.Contains("base-t") || t.Contains("base-tx") || t.Contains("8p8c") || t.Contains("8p") || t is "rj-45" or "cat6" or "cat5e") return "RJ45";
        return null;
    }

    static JsonObject Convert(Doc d, string maker, string file)
    {
        string T(string k) => d.Top.TryGetValue(k, out var v) ? v : "";
        List<Dictionary<string, string>> L(string k) => d.Lists.TryGetValue(k, out var v) ? v : [];
        var model = T("model").Length > 0 ? T("model") : Regex.Replace(file, @"\.ya?ml$", "");
        double.TryParse(T("u_height"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var uh);
        // Weight in kg (the library also uses lb, g and oz).
        double? kg = null;
        if (double.TryParse(T("weight"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var w) && w > 0)
            kg = Math.Round(T("weight_unit").ToLowerInvariant() switch { "lb" => w * 0.45359237, "g" => w / 1000, "oz" => w * 0.0283495, _ => w }, 1);
        // Power: the largest single power supply's maximum draw (one supply carries the load when the other fails).
        var draws = L("power-ports").Select(p => int.TryParse(p.GetValueOrDefault("maximum_draw"), out var x) ? x : 0).Where(x => x > 0).ToList();

        // Each port becomes (type, side, name); runs of the same type, side and name stem become one row of ports.
        var ports = new List<(string Type, string Side, string Name)>();
        var passthrough = L("front-ports").Count > 0 && L("rear-ports").Count > 0;
        // The library doesn't say which face a port is on. Servers and storage have their network ports at the back; switches at the front.
        var backPorts = Regex.IsMatch(maker + " " + model, ServerLike, RegexOptions.IgnoreCase) && !Regex.IsMatch(maker + " " + model, NotServer, RegexOptions.IgnoreCase);
        foreach (var i in L("interfaces"))
            if (PortType(i.GetValueOrDefault("type") ?? "") is { } pt) ports.Add((pt, backPorts || IsRear(i) ? "rear" : "front", i.GetValueOrDefault("name") ?? ""));
        foreach (var p in L("front-ports"))
            if (PortType(p.GetValueOrDefault("type") ?? "") is { } pt) ports.Add((pt, "front", p.GetValueOrDefault("name") ?? ""));
        if (!passthrough)
            foreach (var p in L("rear-ports"))
                if (PortType(p.GetValueOrDefault("type") ?? "") is { } pt) ports.Add((pt, "rear", p.GetValueOrDefault("name") ?? ""));
        foreach (var c in L("console-ports")) ports.Add(("Console", backPorts || IsRear(c) ? "rear" : "front", c.GetValueOrDefault("name") ?? "Console"));
        foreach (var o in L("power-outlets")) ports.Add(("Power", IsRear(o) ? "rear" : "front", o.GetValueOrDefault("name") ?? ""));
        foreach (var p in L("power-ports")) ports.Add(("Power", "rear", p.GetValueOrDefault("name") ?? "PSU"));

        var groups = new JsonArray();
        for (var i = 0; i < ports.Count;)
        {
            var (type, side, name) = ports[i];
            var stem = Stem(name, out var first);
            var j = i + 1;
            while (j < ports.Count && j - i < 96 && ports[j].Type == type && ports[j].Side == side && Stem(ports[j].Name, out var n) == stem && n == first + (j - i)) j++;
            var count = j - i;
            groups.Add(new JsonObject
            {
                ["type"] = type, ["count"] = count, ["rows"] = count >= 16 && type is "RJ45" or "SFP" or "SFP+" or "SFP28" or "LC" or "SC" or "Power" or "Krone" ? 2 : 1,
                ["side"] = side, ["prefix"] = count == 1 && first < 0 ? Cut(name, 24) + " " : Cut(stem, 24), ["start"] = first < 0 ? 1 : first,
            });
            i = j;
        }

        var outlets = L("power-outlets").Count;
        var net = ports.Count(p => p.Type is "RJ45" or "SFP" or "SFP+" or "SFP28" or "QSFP");
        var category = passthrough ? "Patch panel" : outlets > 0 ? "Power"
            : Regex.IsMatch(maker + " " + model, @"PowerEdge|ProLiant|ThinkSystem|Supermicro|server", RegexOptions.IgnoreCase) ? "Server"
            : Regex.IsMatch(model, @"FortiGate|firewall|PA-\d|ASA", RegexOptions.IgnoreCase) ? "Firewall"
            : Regex.IsMatch(model, Storage, RegexOptions.IgnoreCase) ? "Storage"
            : Regex.IsMatch(model, @"UPS|Smart-UPS|SMT|SRT", RegexOptions.IgnoreCase) ? "Power"
            : net >= 8 ? "Switch" : "Other";
        return new JsonObject
        {
            ["maker"] = T("manufacturer").Length > 0 ? T("manufacturer") : maker, ["model"] = model, ["partNumber"] = T("part_number"),
            ["units"] = (int)Math.Ceiling(Math.Max(0, uh)), ["fullDepth"] = T("is_full_depth").Equals("true", StringComparison.OrdinalIgnoreCase),
            ["airflow"] = T("airflow"), ["kg"] = kg, ["watts"] = draws.Count > 0 ? draws.Max() : null,
            ["category"] = category, ["passthrough"] = passthrough, ["groups"] = groups,
            ["source"] = Home + "/blob/master/device-types/" + Seg(maker) + "/" + Seg(file),
        };
    }
    const string Storage = @"\bNAS\b|RackStation|DiskStation|PowerVault|storage";
    // Keep in step with the version 12 upgrade in src/js/store.js.
    const string ServerLike = @"PowerEdge|ProLiant|ThinkSystem|Supermicro|\bserver\b|" + Storage;
    const string NotServer = @"console server|terminal server|\bswitch\b";
    static bool IsRear(Dictionary<string, string> p) => Regex.IsMatch((p.GetValueOrDefault("name") ?? "") + " " + (p.GetValueOrDefault("label") ?? ""), @"\brear\b|\bback\b", RegexOptions.IgnoreCase);
    /** "GigabitEthernet1/0/12" → stem "GigabitEthernet1/0/", number 12. No trailing number: the whole name and -1. */
    static string Stem(string name, out int number)
    {
        var m = Regex.Match(name, @"^(.*?)(\d{1,4})$");
        if (m.Success && int.TryParse(m.Groups[2].Value, out number)) return m.Groups[1].Value;
        number = -1; return name;
    }
    static string Cut(string s, int n) => s.Length > n ? s[..n] : s;
}
