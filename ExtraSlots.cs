using System.Reflection;
using System.Text.Json;

using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Utils.Cloners;
using SPTarkov.Common.Models.Logging;

namespace GOL;

// Adds the slots the weapon builder was missing on the GOL: front / rear iron sight, the barrel mount, the underside mounts (mod_mount_000 / 001)
// and the two side rails (mod_mount_002 / 003). They are the slot names of the rig nodes in Unity (weapon_gol_animation.prefab).
//
// Why they were missing: the GOL is a clone of the DVL-10 and the DVL-10 has none of them; the builder only shows slots the item declares.
//
// What each slot accepts is read from the LIVE DATABASE, so only vanilla (or other mods') parts can end up in it, nothing is hard-coded:
// the "sourceWeapons" (default: M4A1 and HK 416A5, rail rifles with the full set of iron sights and handguard mounts) are walked through all their
// slots, and every item listed in a slot called one of "fromSlots" is allowed. "categories" (optional) keeps only items under a category with
// that name (e.g. "Mount"); "extraItems" / "excludeItems" are item ids to add / remove.
//
// Runs at PostLoad like GOLMuzzleSlot, edits existing templates only (no items added).
//
// "onlyItems" (optional) makes a slot accept exactly those item ids and nothing else.
// "excludeNameContains" (optional) removes every item whose internal name contains one of the given strings, e.g. ["elcan"]. The log lists what was removed.
//
// config.json:
//   "extraSlots": { "enabled": true, "sourceWeapons": [ ...ids ], "slots": [ { "name": "...", "fromSlots": [...], "categories": [...], "extraItems": [], "excludeItems": [] } ] }
[Injectable(TypePriority = OnLoadOrder.PostLoad)]
public class GOLExtraSlots(
    ISptLogger<GOLExtraSlots> logger,
    TemplateTable templateTable,
    LocaleTable localeTable,
    ICloner cloner) : IOnLoad
{
    private const string Tag = "[GOL slots] ";

    private sealed class SlotSpec
    {
        public string name { get; set; } = "";
        public List<string> fromSlots { get; set; } = new();
        public List<string> categories { get; set; } = new();
        public List<string> extraItems { get; set; } = new();
        public List<string> excludeItems { get; set; } = new();
        // items whose internal template name (the _name in items.json, e.g. "mount_all_ncstar_mpr45") CONTAINS one of these strings are removed from the slot (case-insensitive)
        public List<string> excludeNameContains { get; set; } = new();
        // if not empty, the slot accepts EXACTLY these item ids (nothing is read from the source weapons)
        public List<string> onlyItems { get; set; } = new();
        // Names as the player sees them in game (English locale Name or ShortName, e.g. 'Keymod adapter'). Case, spaces and punctuation are ignored,
        // 'lock' counts as 'lok', and a match is 'contains'. excludeNames removes the matching items from the slot; onlyNames keeps ONLY the matching
        // items out of what the slot would otherwise accept. The log lists every item each entry matched and warns about entries that matched nothing.
        public List<string> excludeNames { get; set; } = new();
        public List<string> onlyNames { get; set; } = new();
    }

    private sealed class ExtraCfg
    {
        public bool enabled { get; set; } = true;
        // M4A1, HK 416A5
        public List<string> sourceWeapons { get; set; } = new() { "5447a9cd4bdc2dbd208b4567", "5bb2475ed4351e00853264e3" };
        public List<SlotSpec> slots { get; set; } = DefaultSlots();
    }

    private static readonly string[] MountSlotNames =
        { "mod_mount", "mod_mount_000", "mod_mount_001", "mod_mount_002", "mod_mount_003", "mod_mount_004", "mod_mount_005" };

    private static List<SlotSpec> DefaultSlots()
    {
        var list = new List<SlotSpec>
        {
            new() { name = "mod_sight_front", fromSlots = new() { "mod_sight_front" } },
            new() { name = "mod_sight_rear",  fromSlots = new() { "mod_sight_rear" } }
        };
        foreach (var n in new[] { "mod_mount", "mod_mount_000", "mod_mount_001", "mod_mount_002", "mod_mount_003" })
            list.Add(new SlotSpec { name = n, fromSlots = MountSlotNames.ToList(), categories = new() { "Mount" } });
        return list;
    }

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        try { Run(); }
        catch (Exception e) { logger.Error(Tag + "failed: " + e); }
        return Task.CompletedTask;
    }

    private void Run()
    {
        var dir = System.IO.Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;
        var cfgPath = System.IO.Path.Combine(dir, "config.json");
        if (!File.Exists(cfgPath)) { logger.Warning(Tag + "config.json not found, skipped"); return; }

        var opt = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        using var doc = JsonDocument.Parse(File.ReadAllText(cfgPath));
        var cfg = doc.RootElement.TryGetProperty("extraSlots", out var m)
            ? JsonSerializer.Deserialize<ExtraCfg>(m.GetRawText(), opt) ?? new ExtraCfg()
            : new ExtraCfg();
        if (!cfg.enabled) { logger.Info(Tag + "disabled in config.json"); return; }

        var ourWeapons = new List<string>();
        if (doc.RootElement.TryGetProperty("weapons", out var w))
            foreach (var e in w.EnumerateArray()) { var s = e.GetString(); if (!string.IsNullOrEmpty(s)) ourWeapons.Add(s); }
        if (ourWeapons.Count == 0) { logger.Warning(Tag + "no weapons in config.json"); return; }

        var sources = cfg.sourceWeapons.Where(s => templateTable.Items.ContainsKey(new MongoId(s))).ToList();
        foreach (var s in cfg.sourceWeapons.Except(sources)) logger.Warning(Tag + "source weapon not found in database: " + s);
        if (sources.Count == 0) { logger.Warning(Tag + "no source weapon found, nothing added"); return; }

        // walk the source weapons once per distinct set of slot names
        var built = new List<(SlotSpec spec, List<MongoId> ids)>();
        foreach (var spec in cfg.slots)
        {
            if (string.IsNullOrEmpty(spec.name)) continue;
            var from = (spec.fromSlots.Count > 0 ? spec.fromSlots : new List<string> { spec.name }).ToHashSet();
            var found = spec.onlyItems.Count > 0 ? new HashSet<MongoId>() : Collect(sources, from);
            var total = found.Count;
            if (spec.categories.Count > 0 && spec.onlyItems.Count == 0)
            {
                var cats = new HashSet<string>(spec.categories, StringComparer.OrdinalIgnoreCase);
                var kept = found.Where(id => templateTable.Items.TryGetValue(id, out var it) && it != null && InCategory(it, cats)).ToHashSet();
                if (kept.Count == 0 && total > 0)
                {
                    logger.Warning(Tag + spec.name + ": no item matched categories [" + string.Join(", ", spec.categories) + "] out of " + total +
                                   "; using the unfiltered list. Parent chain of one item: " + ChainOf(found.First()));
                }
                else found = kept;
            }
            foreach (var x in spec.onlyItems)
            {
                if (templateTable.Items.ContainsKey(new MongoId(x))) found.Add(new MongoId(x));
                else logger.Warning(Tag + spec.name + ": onlyItems id not found in database: " + x);
            }
            foreach (var x in spec.extraItems)
            {
                if (templateTable.Items.ContainsKey(new MongoId(x))) found.Add(new MongoId(x));
                else logger.Warning(Tag + spec.name + ": extraItems id not found in database: " + x);
            }
            if (spec.onlyNames.Count > 0)
            {
                var keep = new HashSet<MongoId>();
                foreach (var q in spec.onlyNames)
                {
                    var hits = found.Where(id => NameMatches(id, q)).ToList();
                    if (hits.Count == 0) logger.Warning(Tag + spec.name + ": onlyNames entry matched nothing: '" + q + "'");
                    else logger.Info(Tag + spec.name + ": onlyNames '" + q + "' -> " + string.Join(", ", hits.Select(DescribeItem)));
                    foreach (var h in hits) keep.Add(h);
                }
                found = keep;
            }
            foreach (var x in spec.excludeItems) found.Remove(new MongoId(x));
            foreach (var q in spec.excludeNames)
            {
                var hits = found.Where(id => NameMatches(id, q)).ToList();
                if (hits.Count == 0) logger.Warning(Tag + spec.name + ": excludeNames entry matched nothing (not in this slot, or name differs): '" + q + "'");
                else logger.Info(Tag + spec.name + ": excludeNames '" + q + "' removed " + string.Join(", ", hits.Select(DescribeItem)));
                foreach (var h in hits) found.Remove(h);
            }
            if (spec.excludeNameContains.Count > 0)
            {
                var drop = found.Where(id => templateTable.Items.TryGetValue(id, out var it) && it?.Name != null &&
                                             spec.excludeNameContains.Any(p => it.Name.Contains(p, StringComparison.OrdinalIgnoreCase))).ToList();
                foreach (var id in drop) found.Remove(id);
                logger.Info(Tag + spec.name + ": " + drop.Count + " item(s) removed by excludeNameContains [" + string.Join(", ", spec.excludeNameContains) + "]: " +
                            string.Join(", ", drop.Select(id => templateTable.Items.TryGetValue(id, out var t) ? t?.Name : id.ToString())));
            }
            logger.Info(Tag + spec.name + ": " + found.Count + " vanilla item(s) allowed");
            if (spec.name == "mod_mount_000")
                logger.Info(Tag + spec.name + " allowed list (id = internal name): " +
                            string.Join("; ", found.Select(id => id + " = " + (templateTable.Items.TryGetValue(id, out var t2) ? t2?.Name : "?"))));
            if (found.Count > 0) built.Add((spec, found.ToList()));
        }

        foreach (var tpl in ourWeapons)
        {
            if (!templateTable.Items.TryGetValue(new MongoId(tpl), out var gun) || gun?.Properties == null)
            { logger.Warning(Tag + "weapon " + tpl + " not found"); continue; }
            foreach (var (spec, ids) in built) AddSlot(gun, tpl, spec.name, ids, spec.onlyItems.Count > 0);
            logger.Info(Tag + "weapon " + tpl + " slots now: " + string.Join(", ", (gun.Properties.Slots ?? Enumerable.Empty<Slot>()).Select(s => s.Name)));
        }
    }

    // ---- in-game name lookup (English locale) ----
    private Dictionary<string, string>? _en;
    private bool _enTried;

    private Dictionary<string, string>? English()
    {
        if (_enTried) return _en;
        _enTried = true;
        try
        {
            var global = localeTable.GetType().GetProperty("Global")?.GetValue(localeTable) as System.Collections.IDictionary;
            var lazy = global?["en"];
            var val = lazy?.GetType().GetProperty("Value")?.GetValue(lazy);
            _en = val as Dictionary<string, string>;
            if (_en == null) logger.Warning(Tag + "English locale not reachable, excludeNames / onlyNames cannot match");
        }
        catch (Exception e) { logger.Warning(Tag + "English locale lookup failed: " + e.Message); }
        return _en;
    }

    private static string Norm(string s) =>
        new string(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray()).Replace("lock", "lok");

    private string? LocaleText(MongoId id, string field)
    {
        var en = English();
        return en != null && en.TryGetValue(id.ToString() + " " + field, out var v) ? v : null;
    }

    private bool NameMatches(MongoId id, string query)
    {
        var q = Norm(query);
        if (q.Length == 0) return false;
        foreach (var f in new[] { "Name", "ShortName" })
        {
            var t = LocaleText(id, f);
            if (!string.IsNullOrEmpty(t) && Norm(t).Contains(q)) return true;
        }
        return false;
    }

    private string DescribeItem(MongoId id) =>
        (LocaleText(id, "Name") ?? "?") + " [" + (LocaleText(id, "ShortName") ?? "?") + "] (" + id + ")";

    // every item listed in a slot called one of 'names', anywhere in the slot trees of the given weapons
    private HashSet<MongoId> Collect(List<string> weapons, HashSet<string> names)
    {
        var result = new HashSet<MongoId>();
        var seen = new HashSet<MongoId>();
        var stack = new Stack<MongoId>();
        foreach (var wtpl in weapons) stack.Push(new MongoId(wtpl));
        while (stack.Count > 0)
        {
            var id = stack.Pop();
            if (!seen.Add(id)) continue;
            if (!templateTable.Items.TryGetValue(id, out var it) || it?.Properties?.Slots == null) continue;
            foreach (var slot in it.Properties.Slots)
            {
                var wanted = slot.Name != null && names.Contains(slot.Name);
                var filters = slot.Properties?.Filters;
                if (filters == null) continue;
                foreach (var f in filters)
                {
                    if (f.Filter == null) continue;
                    foreach (var cid in f.Filter)
                    {
                        stack.Push(cid);
                        if (wanted) result.Add(cid);
                    }
                }
            }
        }
        return result;
    }

    private bool InCategory(TemplateItem it, HashSet<string> cats)
    {
        var cur = it.Parent;
        for (var i = 0; i < 12; i++)
        {
            if (!templateTable.Items.TryGetValue(cur, out var n) || n == null) return false;
            if (n.Name != null && cats.Contains(n.Name)) return true;
            cur = n.Parent;
        }
        return false;
    }

    private string ChainOf(MongoId id)
    {
        var parts = new List<string>();
        var cur = id;
        for (var i = 0; i < 12; i++)
        {
            if (!templateTable.Items.TryGetValue(cur, out var n) || n == null) break;
            parts.Add(n.Name ?? "?");
            cur = n.Parent;
        }
        return string.Join(" < ", parts);
    }

    private void AddSlot(TemplateItem gun, string gunTpl, string slotName, List<MongoId> ids, bool replaceExisting)
    {
        var p = gun.Properties!;
        var list = (p.Slots ?? Enumerable.Empty<Slot>()).ToList();
        var existing = list.FirstOrDefault(s => s.Name == slotName);
        if (existing != null)
        {
            if (!replaceExisting) { logger.Info(Tag + slotName + " already exists on " + gunTpl + ", left as it is"); return; }
            // "onlyItems" slots: the slot the DVL-10 clone already has gets its allowed list REPLACED
            var ef = existing.Properties?.Filters?.ToList();
            if (ef == null || ef.Count == 0) { logger.Warning(Tag + slotName + " exists on " + gunTpl + " but has no filter object, not changed"); return; }
            for (var i = 0; i < ef.Count; i++)
            {
                if (ef[i].Filter == null) continue;
                ef[i].Filter!.Clear();
                if (i == 0) foreach (var id in ids) ef[i].Filter!.Add(id);
            }
            logger.Info(Tag + slotName + " already existed on " + gunTpl + ": allowed list replaced (" + ids.Count + " item(s))");
            return;
        }

        // same trick as GOLMuzzleSlot: clone a slot the weapon already has (scope slot first) and rename it
        var template = list.FirstOrDefault(s => s.Name == "mod_scope") ?? list.FirstOrDefault(s => s.Name == "mod_mount") ?? list.FirstOrDefault();
        if (template == null) { logger.Warning(Tag + "weapon " + gunTpl + " has no slot to clone"); return; }
        var slot = cloner.Clone(template)!;
        slot.GetType().GetProperty("Name")?.GetSetMethod(true)?.Invoke(slot, new object[] { slotName });
        slot.Id = new MongoId();
        slot.Parent = new MongoId(gunTpl);
        // a cloned slot must never be mandatory
        var req = slot.GetType().GetProperty("Required");
        if (req != null && req.CanWrite && (Nullable.GetUnderlyingType(req.PropertyType) ?? req.PropertyType) == typeof(bool)) req.SetValue(slot, false);

        var filters = slot.Properties?.Filters?.ToList();
        if (filters == null || filters.Count == 0) { logger.Warning(Tag + "slot template has no filter object, " + slotName + " not added"); return; }
        for (var i = 0; i < filters.Count; i++)
        {
            if (filters[i].Filter == null) continue;
            filters[i].Filter!.Clear();
            if (i == 0) foreach (var id in ids) filters[i].Filter!.Add(id);
        }
        list.Add(slot);
        p.Slots = list;
        logger.Info(Tag + "added " + slotName + " to " + gunTpl + " (" + ids.Count + " item(s))");
    }
}
