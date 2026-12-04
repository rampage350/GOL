using System.Reflection;
using System.Text.Json;

using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Services;
using SPTarkov.Server.Core.Utils.Cloners;
using SPTarkov.Common.Models.Logging;

namespace GOL;

// GOL Magnum: bolt-action sniper rifle, 8.6x63mm Norma Magnum.
// Items MUST be added before profiles load, otherwise the server aborts with
// "item(s) were added to the database after profiles loaded". OnLoadOrder.Preload is what the error message asks for.
[Injectable(TypePriority = OnLoadOrder.Preload)]
public class GOLMod(
    ISptLogger<GOLMod> logger,
    TemplateTable templateTable,
    TradersTable tradersTable,
    ICloner cloner,
    LocaleTable localeTable,
    WTTServerCommonLib.WTTServerCommonLib wttCommon) : IOnLoad
{
    private const string Roubles = "5449016a4bdc2d6f028b456f";
    private const string Tag = "[GOL] ";

    private sealed class Config
    {
        public string ammoCaliber { get; set; } = "Caliber86x63";
        public string caliberDisplayName { get; set; } = "8.6x63mm Norma Magnum";
        public List<string> ammoTpls { get; set; } = new();
        public bool addToTraders { get; set; }
        // rifle price = rifleBasePrice x tierMultipliers[loyalty level] x traderMultipliers[trader id] (default 1.0)
        public double rifleBasePrice { get; set; } = 180000;
        public Dictionary<string, double> tierMultipliers { get; set; } = new() { { "1", 1.5 }, { "2", 1.2 }, { "3", 1.0 }, { "4", 0.75 } };
        public Dictionary<string, double> traderMultipliers { get; set; } = new();
        // sell at every trader whose currency is roubles (Fence is skipped, plus anything in excludeTraderIds)
        public List<string> excludeTraderIds { get; set; } = new() { "579dc571d53a0658a154fbec" };
        // item id -> price in roubles (sold at loyalty level 1; ammo price is per round)
        public Dictionary<string, double> magazinePrices { get; set; } = new();
        public Dictionary<string, double> ammoPrices { get; set; } = new();
        // skin items (db/CustomItems/skins_gol.json): they live in the weapon's mod_skin slot (added through extraSlots in config.json)
        public List<string> skins { get; set; } = new();
        public Dictionary<string, double> skinPrices { get; set; } = new();
        public List<string> weapons { get; set; } = new();
        public List<string> magazines { get; set; } = new();
        public Dictionary<string, int> magazineCapacity { get; set; } = new();
        // inventory size: rifle alone = weaponWidth x weaponHeight; each magazine adds magazineExtraSizeDown rows below the rifle when attached
        public int weaponWidth { get; set; } = 6;
        public int weaponHeight { get; set; } = 1;
        public int magazineExtraSizeDown { get; set; } = 1;
        // base stats of the rifle (shown in the inspect window). muzzleVelocity 0 = keep the ammo's own speed
        public double ergonomics { get; set; } = 40;
        public double muzzleVelocity { get; set; } = 0;
        public int effectiveDistance { get; set; } = 1000;
        // slots inherited from the cloned DVL-10 that the GOL mesh already has built in
        public List<string> removeSlots { get; set; } = new() { "mod_barrel", "mod_stock" };
        // the DVL-10 clone is foldable (FoldedSlot = mod_stock): the client logs "Slot with id mod_stock has not been found" once that slot is gone
        public bool disableFolding { get; set; } = true;
    }

    public async Task OnLoadAsync(CancellationToken cancellationToken)
    {
        var asm = Assembly.GetExecutingAssembly();
        var dir = System.IO.Path.GetDirectoryName(asm.Location)!;
        var cfgPath = System.IO.Path.Combine(dir, "config.json");
        var cfg = File.Exists(cfgPath)
            ? JsonSerializer.Deserialize<Config>(File.ReadAllText(cfgPath)) ?? new Config()
            : new Config();

        logger.Info(Tag + "build 1.0.0 (ergonomics " + cfg.ergonomics + ", eff. distance " + cfg.effectiveDistance + ")");
        // 1. items from db/CustomItems/*.json (weapon, magazines, ammo: clone, locales, handbook, flea) + bundle registration
        await wttCommon.CustomItemServiceExtended.CreateCustomItems(asm);

        // 2. caliber / chamber / magazine wiring
        try { Wire(cfg); }
        catch (Exception e) { logger.Error(Tag + "wiring failed: " + e); }

        // 3. trader stock
        if (cfg.addToTraders)
        {
            try { AddToTraders(cfg); }
            catch (Exception e) { logger.Error(Tag + "trader assort failed: " + e); }
        }
        logger.Info(Tag + "loaded");
    }

    private bool Get(string tpl, out TemplateItem item)
    {
        if (templateTable.Items.TryGetValue(new MongoId(tpl), out var found) && found != null) { item = found; return true; }
        item = null!;
        return false;
    }

    // Sets a numeric template property by name (reflection keeps this independent of int / int? / double? property types).
    private void SetNum(object? target, string name, double value)
    {
        if (target == null) return;
        var pi = target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        if (pi == null || !pi.CanWrite) { logger.Warning(Tag + "property not found/writable: " + name); return; }
        var type = Nullable.GetUnderlyingType(pi.PropertyType) ?? pi.PropertyType;
        pi.SetValue(target, Convert.ChangeType(value, type));
    }

    private static void Fill(IEnumerable<Slot>? slots, IEnumerable<MongoId> ids, bool replace)
    {
        if (slots == null) return;
        foreach (var s in slots)
        {
            var filters = s.Properties?.Filters;
            if (filters == null) continue;
            foreach (var f in filters)
            {
                if (f.Filter == null) continue;
                if (replace) f.Filter.Clear();
                foreach (var id in ids) f.Filter.Add(id);
            }
        }
    }

    // Clears the folding stock inherited from the DVL-10 and drops removed slot names from RequiredSlots (reflection: property types differ between builds).
    private void DisableFolding(object p)
    {
        var t = p.GetType();
        var fold = t.GetProperty("Foldable");
        if (fold != null && fold.CanWrite && (Nullable.GetUnderlyingType(fold.PropertyType) ?? fold.PropertyType) == typeof(bool)) fold.SetValue(p, false);
        var slot = t.GetProperty("FoldedSlot");
        if (slot != null && slot.CanWrite && slot.PropertyType == typeof(string)) slot.SetValue(p, "");
        var req = t.GetProperty("RequiredSlots")?.GetValue(p) as System.Collections.IList;
        if (req != null && !req.IsReadOnly && !req.IsFixedSize)
            for (var i = req.Count - 1; i >= 0; i--)
                if (req[i] is string name && (name == "mod_stock" || name == "mod_barrel")) req.RemoveAt(i);
        logger.Info(Tag + "folding stock disabled (Foldable=false, FoldedSlot cleared)");
    }

    private void ApplyStats(object p, Config cfg, List<MongoId> ammo)
    {
        SetNum(p, "Ergonomics", cfg.ergonomics);
        SetNum(p, "bEffDist", cfg.effectiveDistance);
        logger.Info(Tag + "stats applied: Ergonomics " + cfg.ergonomics + ", bEffDist " + cfg.effectiveDistance);

        // The "Muzzle velocity" row is ammo speed x (1 + weapon Velocity / 100), so the rifle's Velocity is worked out
        // from the speed of the default ammo (first entry of ammoTpls) to land on cfg.muzzleVelocity.
        if (cfg.muzzleVelocity > 0 && ammo.Count > 0 && templateTable.Items.TryGetValue(ammo[0], out var a) && a?.Properties != null)
        {
            var speedProp = a.Properties.GetType().GetProperty("InitialSpeed");
            var speed = speedProp?.GetValue(a.Properties) is { } sv ? Convert.ToDouble(sv) : 0;
            if (speed > 0)
            {
                var vel = Math.Round((cfg.muzzleVelocity / speed - 1.0) * 100.0, 2);
                SetNum(p, "Velocity", vel);
                logger.Info(Tag + "muzzle velocity: ammo " + speed + " m/s, weapon Velocity " + vel + "% -> " + cfg.muzzleVelocity + " m/s");
            }
            else logger.Warning(Tag + "could not read InitialSpeed of " + ammo[0] + ", muzzle velocity left unchanged");
        }

        // The caliber row is the localisation of the caliber id; without an entry the client prints the id minus "Caliber".
        if (!string.IsNullOrEmpty(cfg.caliberDisplayName))
        {
            try { SetCaliberName(cfg); }
            catch (Exception e) { logger.Warning(Tag + "could not set caliber display name: " + e.Message); }
        }
    }

    // Locale table accessed by reflection so a renamed member only logs a warning.
    private sealed class LocaleEdit(string key, string value)
    {
        public object? Apply(object? d) { if (d is IDictionary<string, string> dict) dict[key] = value; return d; }
    }

    private void SetCaliberName(Config cfg)
    {
        var global = localeTable.GetType().GetProperty("Global")?.GetValue(localeTable) as System.Collections.IDictionary;
        if (global == null)
        {
            var members = string.Join(", ", localeTable.GetType().GetProperties().Select(p => p.Name + ":" + p.PropertyType.Name));
            logger.Warning(Tag + "LocaleTable.Global not reachable, caliber name not set. Members: " + members);
            return;
        }
        var edit = new LocaleEdit(cfg.ammoCaliber, cfg.caliberDisplayName);
        var count = 0;
        foreach (System.Collections.DictionaryEntry de in global)
        {
            var lazy = de.Value;
            var m = lazy?.GetType().GetMethod("AddTransformer");
            if (m == null) continue;
            var dt = m.GetParameters()[0].ParameterType;
            var inv = dt.GetMethod("Invoke")!;
            var ps = inv.GetParameters();
            if (ps.Length != 1) { logger.Warning(Tag + "AddTransformer parameter is " + dt + ", not a one-argument delegate"); return; }
            var p = System.Linq.Expressions.Expression.Parameter(ps[0].ParameterType, "d");
            var call = System.Linq.Expressions.Expression.Call(System.Linq.Expressions.Expression.Constant(edit), typeof(LocaleEdit).GetMethod("Apply")!, System.Linq.Expressions.Expression.Convert(p, typeof(object)));
            var del = System.Linq.Expressions.Expression.Lambda(dt, System.Linq.Expressions.Expression.Convert(call, inv.ReturnType), p).Compile();
            m.Invoke(lazy, new object[] { del });
            count++;
        }
        logger.Info(Tag + "caliber name: " + cfg.ammoCaliber + " -> " + cfg.caliberDisplayName + " (" + count + " locale(s))");
    }

    // Same mechanism as SetCaliberName, for any locale key (used for the slot title "mod_skin" -> "Skin").
    private void SetLocale(string key, string value)
    {
        var global = localeTable.GetType().GetProperty("Global")?.GetValue(localeTable) as System.Collections.IDictionary;
        if (global == null) { logger.Warning(Tag + "LocaleTable.Global not reachable, locale '" + key + "' not set"); return; }
        var edit = new LocaleEdit(key, value);
        var count = 0;
        foreach (System.Collections.DictionaryEntry de in global)
        {
            var lazy = de.Value;
            var m = lazy?.GetType().GetMethod("AddTransformer");
            if (m == null) continue;
            var dt = m.GetParameters()[0].ParameterType;
            var inv = dt.GetMethod("Invoke")!;
            var ps = inv.GetParameters();
            if (ps.Length != 1) return;
            var p = System.Linq.Expressions.Expression.Parameter(ps[0].ParameterType, "d");
            var call = System.Linq.Expressions.Expression.Call(System.Linq.Expressions.Expression.Constant(edit), typeof(LocaleEdit).GetMethod("Apply")!, System.Linq.Expressions.Expression.Convert(p, typeof(object)));
            var del = System.Linq.Expressions.Expression.Lambda(dt, System.Linq.Expressions.Expression.Convert(call, inv.ReturnType), p).Compile();
            m.Invoke(lazy, new object[] { del });
            count++;
        }
        logger.Info(Tag + "locale " + key + " = " + value + " (" + count + " locale(s))");
    }

    // The skin items are clones of a rail mount: strip its slots and stats so it is just a 1x1 chip that sits in mod_skin.
    private void SetupSkins(Config cfg)
    {
        foreach (var id in cfg.skins)
        {
            if (!Get(id, out var skin) || skin.Properties == null)
            { logger.Error(Tag + "skin " + id + " was not created (check db/CustomItems/skins_gol.json: itemTplToClone / bundle path)"); continue; }
            skin.Properties.Slots = new List<Slot>();
            SetNum(skin.Properties, "Width", 1);
            SetNum(skin.Properties, "Height", 1);
            SetNum(skin.Properties, "Weight", 0.01);
            SetNum(skin.Properties, "Ergonomics", 0);
            SetNum(skin.Properties, "Recoil", 0);
            SetNum(skin.Properties, "ExtraSizeLeft", 0);
            SetNum(skin.Properties, "ExtraSizeRight", 0);
            SetNum(skin.Properties, "ExtraSizeUp", 0);
            SetNum(skin.Properties, "ExtraSizeDown", 0);
            logger.Info(Tag + "skin " + id + " ready");
        }
        if (cfg.skins.Count > 0)
        {
            try { SetLocale("mod_skin", "Skin"); }
            catch (Exception e) { logger.Warning(Tag + "could not set slot title for mod_skin: " + e.Message); }
        }
    }

    private void Wire(Config cfg)
    {
        // Only keep ammo ids that really exist: an unknown id in a filter makes the client crash (Magazine..ctor NRE).
        var ammo = new List<MongoId>();
        foreach (var a in cfg.ammoTpls)
        {
            if (Get(a, out _)) ammo.Add(new MongoId(a));
            else logger.Warning(Tag + "ammo tpl not found in database, skipped: " + a + " (check config.json ammoTpls and db/CustomItems/ammo_gol.json)");
        }
        logger.Info(Tag + "ammo types in use: " + string.Join(", ", ammo.Select(x => x.ToString())));
        var mags = cfg.magazines.Where(m => Get(m, out _)).Select(m => new MongoId(m)).ToList();

        // A real magazine that takes .338 / 7.62 ammo, used as a source for the Cartridges slot when the cloned item has none.
        var magParent = new MongoId("5448bc234bdc2d3c308b4569");
        var ours = cfg.magazines.Select(x => new MongoId(x)).ToHashSet();
        TemplateItem? donorMag = null;
        foreach (var kv in templateTable.Items)
        {
            var it = kv.Value;
            if (it == null || ours.Contains(kv.Key) || !it.Parent.Equals(magParent)) continue;
            var f0 = it.Properties?.Cartridges?.FirstOrDefault()?.Properties?.Filters?.FirstOrDefault()?.Filter;
            if (f0 != null && f0.Any()) { donorMag = it; logger.Info(Tag + "donor magazine for Cartridges: " + kv.Key + " (" + it.Name + ")"); break; }
        }

        foreach (var m in cfg.magazines)
        {
            if (!Get(m, out var mag)) { logger.Error(Tag + "magazine " + m + " was not created. Is the clone id in db/CustomItems/mag_gol.json valid?"); continue; }
            if (mag.Properties == null) continue;

            var hasCart = mag.Properties.Cartridges != null && mag.Properties.Cartridges.Any();
            if (!hasCart)
            {
                if (donorMag?.Properties?.Cartridges == null) { logger.Error(Tag + "magazine " + m + " has no Cartridges slot and no donor magazine was found."); continue; }
                logger.Warning(Tag + "magazine " + m + " had no Cartridges slot; copying it from the donor magazine");
                var copy = cloner.Clone(donorMag.Properties.Cartridges)!;
                foreach (var slot in copy) { slot.Id = new MongoId(); slot.Parent = new MongoId(m); }
                mag.Properties.Cartridges = copy;

                foreach (var name in new[] { "ReloadMagType", "LoadUnloadModifier", "CheckTimeModifier", "CheckOverride", "MalfunctionChance",
                                             "MagAnimationIndex", "magAnimationIndex", "CanFast", "CanHit", "CanAdmin", "VisibleAmmoRangesString",
                                             "IsMagazineForStationaryWeapon", "MagazineWithBelt" })
                {
                    var pi = mag.Properties.GetType().GetProperty(name);
                    if (pi == null || !pi.CanWrite || !pi.CanRead) continue;
                    if (pi.GetValue(mag.Properties) == null) pi.SetValue(mag.Properties, pi.GetValue(donorMag.Properties));
                }
            }

            // inventory size: the magazine grows the rifle downwards by N rows while it is attached
            SetNum(mag.Properties, "ExtraSizeLeft", 0);
            SetNum(mag.Properties, "ExtraSizeRight", 0);
            SetNum(mag.Properties, "ExtraSizeUp", 0);
            SetNum(mag.Properties, "ExtraSizeDown", cfg.magazineExtraSizeDown);

            Fill(mag.Properties.Cartridges, ammo, true);
            if (cfg.magazineCapacity.TryGetValue(m, out var cap))
                foreach (var slot in mag.Properties.Cartridges!) slot.MaxCount = cap;
            logger.Info(Tag + "magazine " + m + ": capacity " + (cfg.magazineCapacity.TryGetValue(m, out var c2) ? c2 : -1) + ", ExtraSizeDown " + cfg.magazineExtraSizeDown);
        }

        SetupSkins(cfg);

        foreach (var w in cfg.weapons)
        {
            if (!Get(w, out var gun)) { logger.Error(Tag + "weapon " + w + " was not created. Is itemTplToClone valid?"); continue; }
            var p = gun.Properties!;

            // drop slots that are baked into the GOL model (inherited from the DVL-10 clone)
            if (p.Slots != null && cfg.removeSlots.Count > 0)
            {
                var before = p.Slots.Count();
                p.Slots = p.Slots.Where(sl => !cfg.removeSlots.Contains(sl.Name)).ToList();
                logger.Info(Tag + "weapon " + w + ": removed " + (before - p.Slots.Count()) + " slot(s) (" + string.Join(", ", cfg.removeSlots) + ")");
            }
            if (cfg.disableFolding) DisableFolding(p);
            SetNum(p, "Width", cfg.weaponWidth);
            SetNum(p, "Height", cfg.weaponHeight);
            p.AmmoCaliber = cfg.ammoCaliber;
            ApplyStats(p, cfg, ammo);
            Fill(p.Chambers, ammo, true);

            foreach (var slot in p.Slots ?? Enumerable.Empty<Slot>())
                if (slot.Name == "mod_magazine") Fill(new[] { slot }, mags, true);

            logger.Info(Tag + "weapon " + w + " set to " + cfg.ammoCaliber + ", " + mags.Count + " magazine(s), " + (p.Slots?.Count() ?? 0) + " slot(s) left: " +
                        string.Join(", ", (p.Slots ?? Enumerable.Empty<Slot>()).Select(s => s.Name)));
        }
    }

    private static object? Prop(object? o, string name) =>
        o?.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)?.GetValue(o);

    // Vanilla traders that sell for roubles. Used when the trader table cannot be enumerated.
    private static readonly string[] KnownRubleTraders =
    {
        "54cb50c76803fa8b248b4571", // Prapor
        "54cb57776803fa99248b456e", // Therapist
        "58330581ace78e27b8b10cee", // Skier
        "5ac3b934156ae10c4430e83c", // Ragman
        "5c0647fdd443bc2504c2d371"  // Jaeger
    };

    private Dictionary<string, Trader> FindTraders()
    {
        var found = new Dictionary<string, Trader>();
        var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var members = new List<string>();
        for (var t = tradersTable.GetType(); t != null && t != typeof(object); t = t.BaseType)
        {
            foreach (var pi in t.GetProperties(flags | BindingFlags.DeclaredOnly))
            {
                members.Add(pi.Name + ":" + pi.PropertyType.Name);
                try { Collect(pi.GetValue(pi.GetIndexParameters().Length == 0 ? tradersTable : null), found); } catch { }
            }
            foreach (var fi in t.GetFields(flags | BindingFlags.DeclaredOnly))
            {
                members.Add(fi.Name + ":" + fi.FieldType.Name);
                try { Collect(fi.GetValue(tradersTable), found); } catch { }
            }
        }
        foreach (var id in KnownRubleTraders)
        {
            if (found.ContainsKey(id)) continue;
            try { var tr = tradersTable.GetTrader(new MongoId(id)); if (tr != null) found[id] = tr; } catch { }
        }
        if (found.Count == 0) logger.Warning(Tag + "no traders found. TradersTable members: " + string.Join(", ", members));
        return found;
    }

    private static void Collect(object? value, Dictionary<string, Trader> into)
    {
        if (value is System.Collections.IDictionary d)
        {
            foreach (System.Collections.DictionaryEntry e in d)
                if (e.Value is Trader tr && e.Key != null) into[e.Key.ToString()!] = tr;
        }
    }

    private void AddToTraders(Config cfg)
    {
        var exclude = cfg.excludeTraderIds.ToHashSet();
        foreach (var (id, trader) in FindTraders())
        {
            if (exclude.Contains(id) || trader.Assort == null) continue;
            var cur = Prop(Prop(trader, "Base"), "Currency")?.ToString() ?? "";
            var name = Prop(Prop(trader, "Base"), "Nickname")?.ToString() ?? id;
            if (!cur.Equals("RUB", StringComparison.OrdinalIgnoreCase) && !cur.Contains("rouble", StringComparison.OrdinalIgnoreCase))
            {
                logger.Info(Tag + "skipped " + name + " (currency '" + cur + "')");
                continue;
            }
            var tm = cfg.traderMultipliers.TryGetValue(id, out var m) ? m : 1.0;
            var n = 0;
            foreach (var tpl in cfg.weapons)
                foreach (var tier in cfg.tierMultipliers.OrderBy(k => int.Parse(k.Key)))
                {
                    AddOffer(trader, tpl, int.Parse(tier.Key), Math.Round(cfg.rifleBasePrice * tier.Value * tm));
                    n++;
                }
            foreach (var mag in cfg.magazines)
                if (cfg.magazinePrices.TryGetValue(mag, out var mp)) { AddOffer(trader, mag, 1, mp); n++; }
            foreach (var kv in cfg.ammoPrices)
                if (Get(kv.Key, out _)) { AddOffer(trader, kv.Key, 2, kv.Value); n++; }
            foreach (var kv in cfg.skinPrices)
                if (Get(kv.Key, out _)) { AddOffer(trader, kv.Key, 2, kv.Value); n++; }
            logger.Info(Tag + "added " + n + " offer(s) to " + name + " (" + id + ", rifle price x" + tm + ")");
        }
    }

    private static void AddOffer(Trader trader, string tpl, int loyalty, double price)
    {
        var id = new MongoId();
        trader.Assort!.Items.Add(new Item
        {
            Id = id,
            Template = new MongoId(tpl),
            ParentId = "hideout",
            SlotId = "hideout",
            Upd = new Upd { UnlimitedCount = true, StackObjectsCount = 999999 }
        });
        trader.Assort.BarterScheme[id] = new List<List<BarterScheme>>
        {
            new() { new BarterScheme { Count = price, Template = new MongoId(Roubles) } }
        };
        trader.Assort.LoyalLevelItems[id] = loyalty;
    }
}
