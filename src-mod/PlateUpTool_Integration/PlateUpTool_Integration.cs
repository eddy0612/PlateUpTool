using Kitchen;
using KitchenLib;
using KitchenLib.Event;
using System.Reflection;
namespace PlateUpTool_Integration
{
    public class PlateUpTool_Integration : BaseMod
    {
        // ========= Constants ===========
        public const string MOD_ID = "com.eddy0612.plateuptool";
        public const string MOD_NAME = "PlateUpTool";
        // 1.1.0: the client<->host protocol changed (version 3) - an export reply now carries the design
        // rather than a URL, and every reply has to answer a request carrying a matching token.  Host and
        // client have to be on the same version, which is what PUT_Net's protocol check reports.
        public const string MOD_VERSION = "1.1.0";

        // ========= Class wide variables ===========
        internal static KitchenLib.Logging.KitchenLogger Logger;

        // ========= Constructors ===========
        /* When object is created, register with the KitchenLib Mod Manager */
        public PlateUpTool_Integration() : base(MOD_ID, MOD_NAME, "eddy0612", MOD_VERSION, "", ">=1.4.3", Assembly.GetExecutingAssembly()) { }

        // ========= Diagnostic Routines ===========
        public static void TDbg(string msg) {
            Logger.LogInfo("plateuptool_integration [I] : " + msg);
        }

        public static void TWarn(string msg) {
            Logger.LogWarning("plateuptool_integration [W] : " + msg);
        }

        public static void TError(string msg) {
            Logger.LogError("plateuptool_integration [W] : " + msg);
        }

        // ========= Initial MOD load function which does main setup ===========
        protected override void OnPostActivate(KitchenMods.Mod mod)
        {
            Logger = InitLogger();
            TDbg("Initialize start");
            initPauseMenu();
            initNetView();
            TDbg("Initialized");
        }

        // ========= Setup the invisible object that carries Export/Import traffic ===========
        // One KitchenLib call, made on every machine that runs this mod, and it is in PUT_Net.cs:
        // PUT_NetSystem.RegisterNetViewType().
        //
        //   * KitchenLib's ViewCreator system keeps exactly one entity carrying our marker component and
        //     asks the game for a view of our type for it (CRequiresView + CPersistThroughSceneChanges +
        //     CDoNotPersist), so we do not hand-roll that entity ourselves.
        //
        //   * KitchenLib's own LocalViewRouter.GetPrefab prefix (KitchenLib.Patches.LocalViewRouter_Patch)
        //     answers "which GameObject belongs to this view type" for anything in that same table by
        //     building one and adding the view component we registered.  Our view carries no meshes,
        //     sprites or UI, so that bare GameObject is already the invisible carrier we want - the reason
        //     AddViewType exists (handing KitchenLib a prefab) is the part RegisterView took over.
        //
        // The ID is the same MOD_ID-hashed number AddViewType used to mint, worked out in PUT_Net.cs.  The
        // host only ever broadcasts that number, so a client has to arrive at the identical one from the
        // identical constant string before its CreateView can find a prefab - which it does.
        //
        // KitchenLib's systems are injected into every world (KitchenMods.ModPack.Inject applies no mode
        // filter), so the marker entity exists in client worlds too - inert, because the system that turns
        // CRequiresView into a real view object plus a CLinkedView identifier (AddNewViews) has no
        // [FilterModes] attribute of its own, so the game's WorldBootstrapper defaults its ModeFilter to
        // GameSetupMode.Server and it is never created in a client world.  Other view systems do look at
        // CRequiresView, but only act on CLinkedView, which a client world never gets for us.  Everything
        // that must be host-only lives in PUT_NetSystem instead.
        private void initNetView()
        {
            if (PUT_NetSystem.RegisterNetViewType())
            {
                // Worth logging: two different games in a session showing different ids here are running
                // different PlateUpTool versions, which is exactly the case the payload protocol version
                // check complains about.
                TDbg("Registered PlateUpTool net view type (id " + (int)PUT_NetSystem.NetViewId + ").");
            }
            // A refusal is already logged inside RegisterNetViewType.  Nothing sensible is left to do at
            // activation time: a client that asks for Export/Import then ends up with the "the host has to
            // run PlateUpTool too" message rather than a silent nothing.
        }

        // ========= Setup the Menu item ===========
        private void initPauseMenu()
        {
            ModsPreferencesMenu<MenuAction>.RegisterMenu(MOD_NAME, typeof(PUT_Menu<MenuAction>), typeof(MenuAction));
            Events.PlayerPauseView_SetupMenusEvent += (s, args) => {
                args.addMenu.Invoke(args.instance, new object[] { typeof(PUT_Menu<MenuAction>), new PUT_Menu<MenuAction>(args.instance.ButtonContainer, args.module_list) });
            };
        }

    }
}
