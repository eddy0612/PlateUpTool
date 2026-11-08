using Kitchen;
using KitchenLib;
using KitchenLib.Event;
using System.Reflection;
using UnityEngine;   // Vector3.zero for the ViewUtils.RegisterView call
namespace PlateUpTool_Integration
{
    public class PlateUpTool_Integration : BaseMod
    {
        // ========= Constants ===========
        public const string MOD_ID = "com.eddy0612.plateuptool";
        public const string MOD_NAME = "PlateUpTool";
        public const string MOD_VERSION = "0.0.5";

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
        // Two KitchenLib calls, and both of them have to happen on every machine that runs this mod:
        // the host broadcasts "create view <id>", so every machine receiving that message has to know
        // what <id> means *and* what GameObject to build for it.
        //
        // 1) AddViewType mints the ID as MD5(modID + ":net") (identical on host and client) and hands
        //    KitchenLib the prefab builder.  KitchenLib's own LocalViewRouter.GetPrefab patch
        //    (CustomViewTypePrefabPatch) then serves it lazily, so we need no GetPrefab patch of ours.
        //
        //    It is marked [Obsolete] with "please use ViewUtils.RegisterView", but that alternative
        //    does not register a prefab at all, and given a view *name* it invents the ID with
        //    VariousUtils.GetID(name) - not mod-scoped, and unknown to KitchenLib's prefab patch, which
        //    is why KitchenLib writes its own GetPrefab patches for its own three achievement views.
        //    So AddViewType is kept: in this KitchenLib version it is the only public way to attach a
        //    prefab to a custom view type (CustomViewType.Register itself is internal).  The pragma is
        //    scoped to the single line that needs it.
        //
        // 2) ViewUtils.RegisterView is KitchenLib's "keep exactly one entity carrying this marker
        //    component, and ask the game for a view of this type for it" system (ViewCreator), so we
        //    do not hand-roll CreateEntity + CRequiresView + CPersistThroughSceneChanges + CDoNotPersist
        //    ourselves.  KitchenLib's systems are injected into every world (KitchenMods.ModPack.Inject
        //    applies no mode filter), so that entity also exists in client worlds - where it is inert,
        //    because the system that turns CRequiresView into a real view object plus a CLinkedView
        //    identifier (AddNewViews) has no [FilterModes] attribute of its own, so its ModeFilter
        //    defaults to GameSetupMode.Server and it is never created in a client world.  Other view
        //    systems do look at CRequiresView, but only act on CLinkedView, which a client world never
        //    gets for us.  Everything that must be host-only lives in PUT_NetSystem instead.
        private void initNetView()
        {
#pragma warning disable 618 // AddViewType: the only public prefab registration (see the note above).
            KitchenLib.Views.CustomViewType viewType = AddViewType("net", () => PUT_NetView.BuildPrefab());
#pragma warning restore 618
            if (viewType == null)
            {
                TWarn("Could not register the PlateUpTool net view - Export/Import from a client will fall back to telling the player the host is missing the mod.");
                return;
            }
            if (!PUT_NetSystem.HaveNetViewType)
            {
                // KitchenLib's ViewCreator adds to a static table, so ask it only once per game session.
                PUT_NetSystem.HaveNetViewType = true;
                KitchenLib.Utils.ViewUtils.RegisterView(viewType, typeof(PUT_NetViewTag), typeof(PUT_NetView), ViewMode.Screen, Vector3.zero);
            }
            TDbg("Registered PlateUpTool net view type.");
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
