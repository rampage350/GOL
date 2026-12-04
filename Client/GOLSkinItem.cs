// GOL skin item runtime script. It sits on the skin item's prefab (the thing that is attached to the weapon's "mod_skin" slot).
//
// Attached to a weapon (the prefab has an ancestor named slotName): hides its own little chip mesh, finds the weapon's body renderers
// (stock / barrel / bolt / trigger, NOT anything below another mod_* slot) and gives them a copy of their own material with the
// albedo texture swapped for skinTexture. Normal map, shader and settings come from the weapon's own material, so nothing else is shipped.
// Detached / in the stash / in the icon renderer (no mod_skin ancestor): shows the chip, touches nothing.
// Destroyed or disabled: the weapon's original materials are put back.
//
// IMPORTANT: this file is compiled TWICE with the same assembly name "GOLSkins": by Unity (GOLSkins.asmdef, so the bundle stores a script
// reference to assembly "GOLSkins") and into the client plugin GOLSkins.dll (Client/GOLSkins.csproj, loaded by BepInEx). Keep it the same file.
using System.Collections.Generic;
using UnityEngine;

namespace GOLSkins
{
    public class GOLSkinItem : MonoBehaviour
    {
        public Texture2D skinTexture;
        public string slotName = "mod_skin";
        public string[] targetRenderers = new string[] { "stock", "barrel", "bolt", "trigger" };
        // -1 = keep the weapon material's own smoothness; 0..1 = override (a glossy devil skin, say)
        public float smoothness = -1f;

        class Entry { public Renderer r; public Material[] original; }
        readonly List<Entry> entries = new List<Entry>();
        readonly Dictionary<Material, Material> made = new Dictionary<Material, Material>();
        readonly HashSet<Material> ours = new HashSet<Material>();
        Renderer[] own;
        Transform weaponRoot;
        bool attached;
        int frame;

        void Awake() { own = GetComponentsInChildren<Renderer>(true); }

        void OnEnable() { frame = 0; Refresh(); }

        void OnDisable() { Restore(); }

        void OnDestroy()
        {
            Restore();
            foreach (var m in made.Values) if (m != null) Destroy(m);
            made.Clear(); ours.Clear();
        }

        // the game may re-assign materials while it builds the weapon, so keep checking for a few seconds, then now and then
        void LateUpdate()
        {
            if (!attached) return;
            frame++;
            if (frame < 240 || frame % 120 == 0) Apply();
        }

        void Refresh()
        {
            Transform slot = null;
            for (Transform t = transform.parent; t != null; t = t.parent)
                if (t.name == slotName) { slot = t; break; }
            attached = slot != null;

            if (own != null)
                for (int i = 0; i < own.Length; i++) if (own[i] != null) own[i].enabled = !attached;   // chip only shows in the stash / icon

            if (!attached) { Restore(); return; }
            weaponRoot = null;
            for (Transform t = slot; t != null; t = t.parent)
                if (t.name.ToLowerInvariant() == "weapon_root") { weaponRoot = t; break; }
            if (weaponRoot == null)
            {
                weaponRoot = slot;
                while (weaponRoot.parent != null) weaponRoot = weaponRoot.parent;
            }
            Apply();
        }

        bool IsTarget(Renderer r)
        {
            if (!(r is MeshRenderer) && !(r is SkinnedMeshRenderer)) return false;
            if (r.transform.IsChildOf(transform)) return false;
            string n = r.gameObject.name.ToLowerInvariant();
            bool named = false;
            for (int i = 0; i < targetRenderers.Length; i++)
                if (n == targetRenderers[i].ToLowerInvariant()) { named = true; break; }
            if (!named) return false;
            for (Transform t = r.transform.parent; t != null && t != weaponRoot; t = t.parent)
                if (t.name.StartsWith("mod_")) return false;      // a renderer that belongs to another attachment
            return true;
        }

        Material SkinOf(Material original)
        {
            if (original == null) return null;
            Material m;
            if (made.TryGetValue(original, out m) && m != null) return m;
            m = new Material(original);
            m.name = original.name + "_skin";
            m.mainTexture = skinTexture;
            if (smoothness >= 0f && m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness", smoothness);
            made[original] = m; ours.Add(m);
            return m;
        }

        void Apply()
        {
            if (skinTexture == null || weaponRoot == null) return;
            var all = weaponRoot.GetComponentsInChildren<Renderer>(true);
            for (int k = 0; k < all.Length; k++)
            {
                var r = all[k];
                if (r == null || !IsTarget(r)) continue;
                var cur = r.sharedMaterials;
                bool already = cur.Length > 0;
                for (int i = 0; i < cur.Length; i++) if (!ours.Contains(cur[i])) { already = false; break; }
                if (already) continue;

                Entry e = null;
                for (int i = 0; i < entries.Count; i++) if (entries[i].r == r) { e = entries[i]; break; }
                if (e == null) { e = new Entry(); e.r = r; entries.Add(e); }
                var orig = new Material[cur.Length];
                for (int i = 0; i < cur.Length; i++) orig[i] = ours.Contains(cur[i]) ? (e.original != null && i < e.original.Length ? e.original[i] : cur[i]) : cur[i];
                e.original = orig;

                var skinned = new Material[cur.Length];
                for (int i = 0; i < cur.Length; i++) skinned[i] = SkinOf(orig[i]);
                r.sharedMaterials = skinned;
            }
        }

        void Restore()
        {
            for (int i = 0; i < entries.Count; i++)
                if (entries[i].r != null && entries[i].original != null) entries[i].r.sharedMaterials = entries[i].original;
            entries.Clear();
        }
    }
}
