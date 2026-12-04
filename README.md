# GOL (SPT 4.1.x bundle mod)

GOL Magnum bolt-action sniper rifle, 8.6x63mm Norma Magnum, with a standard 5-round and an extended 10-round magazine and two custom ammo types (FMJ, AP).
Requires WTT-ServerCommonLib (com.wtt.commonlib).

## Build
1. `GOL.dll` is not included: build it. `WTT-ServerCommonLib.dll` is already next to `GOL.csproj`.
2. In this folder: `dotnet build -c Release` (needs the .NET 10 SDK, same as the L115 mod).
3. Copy the contents of `bin/Release/net10.0/` into `SPT/user/mods/GOL/`. That folder must hold GOL.dll, config.json, bundles.json, db/ and bundles/.

## Contents
- `bundles/weapons/gol_magnum.bundle`, `bundles/mags/mag_gol_standard.bundle`, `bundles/mags/mag_gol_extended.bundle` (your Unity builds)
- `db/CustomItems/gol_magnum.json` (rifle, clone of DVL-10), `mag_gol.json` (2 mags), `ammo_gol.json` (2 ammo, clones of .338 Lapua FMJ / AP with caliber Caliber86x63)
- `config.json`: caliber, stats, inventory size, magazine capacity, prices, trader sales (Prapor/Therapist/Skier/Ragman/Jaeger), removed slots
- `Unity/Editor/GOLBuildBundles.cs`: the "GOL Build" menu used to make the bundles

## Not tested (no Unity / .NET / game here)
- gol_magnum.bundle was built from the rig prefab, not a container prefab. If the rifle does not load, a weapon_gol_container.prefab (like the L115 container) is the likely missing piece.
- `bundles.json` dependency keys are copied from the L115 mod. Adjust if textures/effects are missing.
- Handbook category ids (ammo 5b47574386f77428ca22b33b) and the DVL-10 clone id (588892092459774ac91d4b11) are from memory; the server log (`[GOL]` lines) says if an item or slot is missing.
- `removeSlots` removes mod_barrel and mod_stock from the DVL-10 clone; the log lists the slots left.

## Weapon container (needed for the rifle to load)
In Unity: copy `Unity/Editor/GOLContainerBuilder.cs` to Assets/Editor, import the DVL export folder (Content/Weapons/dvl-10/ with its container + controller), run **GOL Build > Build container**, then **GOL Build > Build ALL bundles** and copy the new gol_magnum.bundle into bundles/weapons/.
