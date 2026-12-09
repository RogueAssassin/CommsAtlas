// UniFi equipment specifications from Ubiquiti's own spec site, techspecs.ui.com: form factor (rack units), power, PoE budget, ports,
// dimensions and weight for a model such as USW-Pro-24-PoE or EFG. Only that one host is ever asked, only with GET, with the model
// reduced to letters, digits and hyphens, so a model name can never send the server anywhere else. Answers are kept in the database
// for a week (and a "not found" for a day), so a rack of the same switches asks once.
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

sealed class TechSpecs(Db db)
{
    public const string Host = "https://techspecs.ui.com";
    static readonly TimeSpan Keep = TimeSpan.FromDays(7), KeepMissing = TimeSpan.FromDays(1);
    static readonly SemaphoreSlim Gate = new(2);

    /** The addresses to try for a model, most likely first ("USW Pro 24 PoE" and "USW-Pro-24-PoE" both give usw-pro-24-poe). */
    public static List<string> Slugs(string model)
    {
        var m = Regex.Replace((model ?? "").Trim().ToLowerInvariant(), @"[\s_/.]+", "-");
        m = Regex.Replace(m, @"[^a-z0-9-]", "");
        m = Regex.Replace(m, "-{2,}", "-").Trim('-');
        var list = new List<string>();
        void Add(string s) { s = s.Trim('-'); if (s.Length is > 1 and <= 60 && !list.Contains(s)) list.Add(s); }
        if (m.Length == 0) return list;
        Add(m);
        Add(Regex.Replace(m, "^unifi-", ""));
        Add(Regex.Replace(m, "-(eu|us|au|uk|anz|jp|in|br)$", ""));          // regional SKUs share one spec page
        Add(Regex.Replace(m, "-(\\d+)$", ""));                              // a pack of several (…-3) shares the single unit's page
        return list;
    }

    /** The spec table embedded in a techspecs.ui.com product page (its __NEXT_DATA__ JSON), or null when the page holds none. */
    public static JsonObject? Parse(string html, string url)
    {
        var m = Regex.Match(html ?? "", "<script id=\"__NEXT_DATA__\"[^>]*>(.*?)</script>", RegexOptions.Singleline);
        if (!m.Success) return null;
        JsonNode? root;
        try { root = JsonNode.Parse(m.Groups[1].Value); } catch (System.Text.Json.JsonException) { return null; }
        var sections = new JsonArray();
        string title = "", sku = "";
        var seen = new HashSet<string>();
        void Walk(JsonNode? n, int depth)
        {
            if (n is null || depth > 40) return;
            if (n is JsonArray a) { foreach (var x in a) Walk(x, depth + 1); return; }
            if (n is not JsonObject o) return;
            var type = S(o["__typename"]);
            if (type == "SpecificationEntitySection" && o["features"] is JsonArray feats)
            {
                var label = S(o["section"]?["label"]);
                var rows = new JsonArray();
                // A sub-feature (PoE+ under "Max. PoE Wattage per Port by PSE") is named with its parent so the row reads on its own.
                var names = feats.OfType<JsonObject>().Select(f => (id: S(f["feature"]?["id"]), label: S(f["feature"]?["label"]))).Where(x => x.id.Length > 0)
                    .GroupBy(x => x.id).ToDictionary(g => g.Key, g => g.First().label);
                foreach (var f in feats.OfType<JsonObject>())
                {
                    var name = S(f["feature"]?["label"]);
                    if (name.Length == 0) continue;
                    if (S(f["feature"]?["parentId"]) is { Length: > 0 } pid && names.TryGetValue(pid, out var parent) && parent.Length > 0) name = parent + " › " + name;
                    string value = f["value"] is { } v ? S(v) : f["flag"] is { } fl ? (S(fl).Equals("true", StringComparison.OrdinalIgnoreCase) ? "Yes" : S(fl).Equals("false", StringComparison.OrdinalIgnoreCase) ? "No" : S(fl)) : "";
                    if (value.Length == 0) continue;
                    rows.Add(new JsonObject { ["label"] = Cut(name, 120), ["value"] = Cut(value, 600) });
                }
                if (rows.Count > 0 && seen.Add(label + "|" + rows.Count)) sections.Add(new JsonObject { ["label"] = Cut(label.Length > 0 ? label : "Specifications", 80), ["rows"] = rows });
                return;
            }
            if (title.Length == 0 && o["title"] is JsonValue tv && o["variants"] is JsonArray) title = S(tv); // the product: its name and variants
            if (sku.Length == 0 && type == "StorefrontProductVariant" && o["sku"] is JsonValue sv) sku = S(sv);
            foreach (var kv in o) Walk(kv.Value, depth + 1);
        }
        Walk(root, 0);
        if (sections.Count == 0) return null;
        var all = sections.OfType<JsonObject>().SelectMany(s => (s["rows"] as JsonArray)!.OfType<JsonObject>()).ToList();
        // The first name given that the page has wins (names are in order of preference, not page order).
        string Find(params string[] names) => names.Select(nm => all.FirstOrDefault(r => S(r["label"]).Equals(nm, StringComparison.OrdinalIgnoreCase)))
            .FirstOrDefault(r => r is not null)?["value"]?.ToString() ?? "";
        var form = Find("Form Factor", "Form factor");
        var u = Regex.Match(form, @"(\d+)\s*U\b", RegexOptions.IgnoreCase);
        var facts = new JsonObject
        {
            ["formFactor"] = form,
            ["rackUnits"] = u.Success ? int.Parse(u.Groups[1].Value) : (JsonNode?)null,
            ["maxPower"] = Find("Max. Power Consumption", "Max. power consumption"),
            ["poeBudget"] = Find("Total PoE Availability", "PoE Availability", "Max. PoE Output"), // the wattage first: "Max. PoE Output" is often just "Up to PoE++"
            ["powerMethod"] = Find("Power Method", "Power Input Method", "Power Supply"),
            ["dimensions"] = Find("Dimensions"),
            ["weight"] = Find("Weight"),
            ["rackDepth"] = Find("Supported Rack Depth"),
            ["switching"] = Find("Total Non-Blocking Throughput", "Switching Capacity"),
            ["ports"] = Find("Port Layout", "Networking Interface", "Network Interface"),
        };
        // The port layout is a heading with one row per kind of port under it: "(24) × 1 GbE RJ45, (2) × 10G SFP+".
        var portRows = all.Where(r => S(r["label"]).StartsWith("Port Layout › ", StringComparison.OrdinalIgnoreCase)).ToList();
        if (portRows.Count > 0) facts["ports"] = string.Join(", ", portRows.Select(r => S(r["value"]) + " × " + S(r["label"])["Port Layout › ".Length..]));
        else if (S(facts["ports"]) is "Yes" or "No") facts["ports"] = "";
        return new JsonObject { ["title"] = title, ["sku"] = sku, ["url"] = url, ["facts"] = facts, ["sections"] = sections };
    }
    static string S(JsonNode? n) => n is JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.ToString()) : "";
    static string Cut(string s, int n) => s.Length > n ? s[..n] + "…" : s;

    /** The specs for a model: from the database when fresh, otherwise from techspecs.ui.com. Null when no page matches. */
    public async Task<JsonObject?> Lookup(string model, CancellationToken ct)
    {
        var slugs = Slugs(model);
        if (slugs.Count == 0) return null;
        var cacheKey = "techspecs:v2:" + slugs[0]; // v2: parsed with the PoE budget fix; older entries are read again
        if (db.Setting(cacheKey) is { } kept && JsonNode.Parse(kept) is JsonObject k && DateTimeOffset.TryParse(S(k["at"]), out var at))
        {
            var missing = k["specs"] is null;
            if (DateTimeOffset.UtcNow - at < (missing ? KeepMissing : Keep)) return missing ? null : (JsonObject)k["specs"]!.DeepClone();
        }
        await Gate.WaitAsync(ct);
        try
        {
            using var hc = ReadOnlyHandler.Client(false, followRedirects: true);
            hc.Timeout = TimeSpan.FromSeconds(20);
            hc.MaxResponseContentBufferSize = 8_000_000; // refuse an oversized page while it downloads, not after it is in memory
            hc.DefaultRequestHeaders.UserAgent.ParseAdd("CommsAtlas/1 (+network documentation; techspecs lookup)");
            foreach (var slug in slugs)
            {
                var url = Host + "/unifi/switching/" + slug; // the category in the address is not checked: every product page answers under any of them
                using var res = await hc.GetAsync(url, ct);
                if (!res.IsSuccessStatusCode) continue;
                // An unknown model is sent back to the home page: only a page that is still the product's counts.
                var final = res.RequestMessage?.RequestUri?.AbsolutePath.TrimEnd('/') ?? "";
                if (!final.EndsWith("/" + slug, StringComparison.OrdinalIgnoreCase)) continue;
                var html = await res.Content.ReadAsStringAsync(ct);
                if (html.Length > 8_000_000) continue;
                var specs = Parse(html, Host + "/unifi/switching/" + slug);
                if (specs is null) continue;
                db.SetSetting(cacheKey, new JsonObject { ["at"] = DateTimeOffset.UtcNow.ToString("o"), ["specs"] = specs.DeepClone() }.ToJsonString());
                return specs;
            }
            db.SetSetting(cacheKey, new JsonObject { ["at"] = DateTimeOffset.UtcNow.ToString("o") }.ToJsonString());
            return null;
        }
        finally { Gate.Release(); }
    }
}
