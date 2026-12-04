// BepInEx plugin for the GOL skins.
//
// 1. Its main job is to make BepInEx load GOLSkins.dll, so the game can find GOLSkins.GOLSkinItem (assembly "GOLSkins"), the script the skin bundles refer to.
//
// 2. CRASH GUARD. The client log shows that the game builds the skin items as if they were WEAPONS:
//        "Invalid _weaponObject: skin_gol_tiger"  +  NullReferenceException in WeaponPrefab.OnCreatePoolRoleModel
//        (called from ObjectsFactory.SetupGameObjectWithoutPool, for the stash icon AND when the skin is attached to the GOL).
//    The skin prefab has no WeaponPrefab (checked inside the bundles), so the game adds one itself and it has no _weaponObject.
//    The exception then kills the whole weapon build (blank weapon, "Failed to create item ... GOL Magnum").
//    This patch catches that exception ONLY for objects that carry a GOLSkinItem, removes the WeaponPrefab the game attached, and lets the
//    skin item finish building as a normal attachment. Nothing else in the game is touched.
//    The first time it fires it logs what the game thought the item was (resource type), which tells us the real cause.
using System;
using System.Reflection;
using BepInEx;
using HarmonyLib;
using UnityEngine;

namespace GOLSkins
{
    [BepInPlugin("com.gol.skins", "GOL Skins", "1.1.0")]
    public class GOLSkinPlugin : BaseUnityPlugin
    {
        internal static BepInEx.Logging.ManualLogSource Log;
        static bool reported;

        void Awake()
        {
            Log = Logger;
            Logger.LogInfo("GOL skins runtime loaded (GOLSkins.GOLSkinItem is available to skin bundles)");
            try
            {
                var factory = AccessTools.TypeByName("EFT.ObjectsFactory");
                var target = factory == null ? null : AccessTools.Method(factory, "SetupGameObjectWithoutPool");
                if (target == null)
                {
                    Logger.LogWarning("EFT.ObjectsFactory.SetupGameObjectWithoutPool not found: crash guard NOT installed");
                    return;
                }
                var harmony = new Harmony("com.gol.skins");
                harmony.Patch(target, finalizer: new HarmonyMethod(typeof(GOLSkinPlugin).GetMethod(nameof(Finalizer), BindingFlags.Static | BindingFlags.NonPublic)));
                Logger.LogInfo("crash guard installed on " + factory.FullName + "." + target.Name);
            }
            catch (Exception e)
            {
                Logger.LogWarning("could not install the crash guard: " + e);
            }
        }

        // Runs after SetupGameObjectWithoutPool, also when it threw. Returning null swallows the exception.
        // __0 = the ResourceTypeInfo argument (object, only used for the log line), gameObject = the instantiated prefab.
        static Exception Finalizer(Exception __exception, object __0, GameObject gameObject)
        {
            try
            {
                if (gameObject == null || gameObject.GetComponent<GOLSkinItem>() == null) return __exception;   // not one of ours: leave it alone

                // remove the WeaponPrefab (and anything else weapon-like) the game attached to the skin
                var comps = gameObject.GetComponents<Component>();
                for (int i = 0; i < comps.Length; i++)
                {
                    var c = comps[i];
                    if (c != null && c.GetType().Name == "WeaponPrefab") UnityEngine.Object.Destroy(c);
                }

                if (!reported)
                {
                    reported = true;
                    Log.LogWarning("[guard] skin '" + gameObject.name + "' was set up as resource type '" + (__0 == null ? "null" : __0.ToString()) + "'"
                        + (__exception == null ? " (no exception)" : ", swallowed: " + __exception.GetType().Name + " " + __exception.Message)
                        + ". Please send this line with the next log.");
                }
                return null;
            }
            catch (Exception e)
            {
                Log.LogWarning("[guard] failed: " + e);
                return __exception;
            }
        }
    }
}
