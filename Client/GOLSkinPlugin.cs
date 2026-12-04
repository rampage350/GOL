// Empty BepInEx plugin. Its only job is to make BepInEx load GOLSkins.dll, so that the game can find the script class GOLSkins.GOLSkinItem
// that the skin bundles refer to (assembly "GOLSkins"). The class itself is Unity/Assets/GOLSkins/Runtime/GOLSkinItem.cs, compiled in here too.
using BepInEx;

namespace GOLSkins
{
    [BepInPlugin("com.gol.skins", "GOL Skins", "1.0.0")]
    public class GOLSkinPlugin : BaseUnityPlugin
    {
        void Awake()
        {
            Logger.LogInfo("GOL skins runtime loaded (GOLSkins.GOLSkinItem is available to skin bundles)");
        }
    }
}
