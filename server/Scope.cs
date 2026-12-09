// What each level may change in a workspace, enforced on the server (the browser hides what a level can not do, but a hand-made request could
// still send anything). A workspace is saved whole, so for a Technician the server starts from the stored workspace and applies only the parts
// their level allows; everything else is left as it was and counted.
//
//   Viewer       nothing (refused before this runs)
//   Technician   cables (patch, unpatch, cable details), and on existing devices the field details: IP, MAC, serial, asset tag, platform,
//                firmware, hostname, notes, photo and port details (VLAN, label, status, cable colour)
//   Editor+      everything
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

static class Scope
{
    static readonly string[] TechFields = ["ip", "mac", "serial", "assetTag", "platform", "firmware", "hostname", "notes", "photo", "portMeta"];
    static readonly string[] IdLists = ["sites", "floors", "rooms", "racks", "templates", "devices", "connections", "vlans", "wlans", "rackStandards"];
    static readonly Regex PlainId = new(@"^[A-Za-z0-9_.:-]{1,100}\z");

    static string S(JsonNode? o, string k) => o is JsonObject j && j[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    static IEnumerable<JsonObject> Items(JsonObject w, string k) => (w[k] as JsonArray)?.OfType<JsonObject>() ?? [];

    /// <summary>For every save: record ids are written into the page, so only plain ones are stored. Returns what is wrong, or null.</summary>
    public static string? BadId(JsonObject sent)
    {
        foreach (var list in IdLists)
            foreach (var o in Items(sent, list))
                if (o["id"] is JsonValue v && v.TryGetValue<string>(out var id) && !PlainId.IsMatch(id)) return "an item in " + list + " has an id with characters that are not allowed";
        return null;
    }

    /// <summary>Applies a save by someone below Editor. Returns the workspace to store and how many changes were left out.</summary>
    public static (JsonObject Result, int Dropped) Technician(JsonObject stored, JsonObject sent, string who)
    {
        var dropped = 0;
        var r = (JsonObject)stored.DeepClone();

        // Devices: the stored ones stay, taking only the field details from what was sent. None are added or removed.
        var sentDevices = new Dictionary<string, JsonObject>();
        foreach (var d in Items(sent, "devices")) sentDevices.TryAdd(S(d, "id"), d);
        var devices = new JsonArray();
        var known = new HashSet<string>();
        foreach (var was in Items(stored, "devices"))
        {
            var id = S(was, "id"); known.Add(id);
            var keep = (JsonObject)was.DeepClone();
            if (!sentDevices.TryGetValue(id, out var now)) dropped++;
            else
            {
                foreach (var f in TechFields)
                {
                    if (f == "portMeta" && now[f] is not (null or JsonObject)) { dropped++; continue; }
                    if (f != "portMeta" && now[f] is not (null or JsonValue)) { dropped++; continue; }
                    if (now[f] is { } v) keep[f] = v.DeepClone(); else keep.Remove(f);
                }
                var a = (JsonObject)was.DeepClone(); var b = (JsonObject)now.DeepClone();
                foreach (var f in TechFields) { a.Remove(f); b.Remove(f); }
                if (!JsonNode.DeepEquals(a, b)) dropped++;
            }
            devices.Add(keep);
        }
        dropped += sentDevices.Keys.Count(id => !known.Contains(id));
        r["devices"] = devices;

        // Cables: whatever was sent, between devices that exist, each with its own id.
        var cables = new JsonArray();
        var seen = new HashSet<string>();
        foreach (var c in Items(sent, "connections"))
            if (S(c, "id") is { Length: > 0 } id && known.Contains(S(c["a"], "d")) && known.Contains(S(c["b"], "d")) && seen.Add(id)) cables.Add(c.DeepClone());
            else dropped++;
        r["connections"] = cables;

        // The activity list: their new entries go on top, under their real name and no later than now.
        long Ts(JsonObject h) => h["ts"] is JsonValue v && v.TryGetValue<long>(out var t) ? t : 0;
        var newest = Items(stored, "history").Select(Ts).DefaultIfEmpty(0).Max();
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var added = Items(sent, "history").Where(h => Ts(h) > newest && S(h, "text").Length > 0).Take(50)
            .Select(h => (JsonNode)new JsonObject { ["ts"] = Math.Min(Ts(h), nowMs), ["text"] = S(h, "text") is { Length: > 300 } t ? t[..300] : S(h, "text"), ["by"] = who }).ToList();
        if (added.Count > 0) r["history"] = new JsonArray(added.Concat(Items(stored, "history").Select(h => (JsonNode)h.DeepClone())).Take(400).ToArray());

        return (r, dropped);
    }
}
