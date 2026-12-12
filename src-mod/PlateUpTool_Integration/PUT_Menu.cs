using UnityEngine;
using Kitchen;
using Kitchen.Modules;
using KitchenLib;
using System;
using System.Collections.Generic;   // List<bool> / List<string> for the host's "Import from clients" option
using System.Runtime.Serialization;

namespace PlateUpTool_Integration
{

    public class PUT_Menu<T> : KLMenu<T>
    {
        // Toggle to enable/disable the Dump Data menu action
        public PUT_Menu(Transform container, ModuleList module_list) : base(container, module_list) { }

        internal static string ErrorMessage = null;
        public static PUT_Menu<T> _this = null;

        // Called by the game every time this menu is entered (Kitchen.LocalMenuView.SetMenu calls Setup
        // before putting a menu on screen), so it is the one point every visit passes through.
        public override void Setup(int player_id)
        {
            PlateUpTool_Integration.TDbg("Setting up menu...");

            // ErrorMessage is static, so a notice written by a finished run ("Import finished", "Info
            // written to player.log", a refusal from the host) outlives the visit it was written into and
            // would be shown again as if it were the menu itself.  Only the "Back" button below clears
            // it, and a player who leaves with Escape instead never presses that button: the game's
            // PlayerPauseView closes the whole pause menu without tearing the menus still on its stack
            // down, and neither KitchenLib nor our menu gets told the menu was closed.
            //
            // Dropping the leftover here means a fresh visit always opens on the main PlateUpTool page.
            // Notices that arrive while this menu is open are unaffected: they go through showError,
            // which rebuilds the menu in place and never calls Setup.
            ErrorMessage = null;
            setupMenu();
        }

        public void setupMenu() {
            _this = this;
			ModuleList.Clear();

            if (ErrorMessage == null) {
                New<SpacerElement>();
                New<SpacerElement>();
                // The three sites PlateUpTool knows how to open.  Which one a player picks never travels
                // to the host: it is a number in this player's own request, and the request's answer is the
                // DESIGN, not a link - each machine builds its own URL from this number (PUT_Exporter.BuildSafeUrl).
                AddButton("Open design in PlateUpTool", delegate {
                    ExportToPUT(PUT_Exporter.OptionPublic);
                });
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ENABLE_DEBUG")))
                {
                    AddButton("Open design in PlateUpTool (localhost)", delegate {
                        ExportToPUT(PUT_Exporter.OptionLocalhost);
                    });
                    AddButton("Open design in PlateUpTool (dev)", delegate {
                        ExportToPUT(PUT_Exporter.OptionDev);
                    });
                }
                AddButton("Import design from clipboard", delegate {
                    ImportFromPUT();
                });

                // ---- who may import ---------------------------------------------------------------
                // Host side: the switch itself, shown only to the hosting player of a networked game (see
                // PUT_Net.IsNetworkHost - single player has nobody to gate and a client has no gate of its
                // own to offer).  Deliberately not a KitchenLib BoolPreference: nothing here is saved, so
                // every load starts back at "Host only" and only this run's host can open it, which is
                // what the setting is for.  PUT_NetSystem keeps the value, and broadcasts it to the clients.
                if (PUT_Net.IsNetworkHost() && PUT_NetSystem.Instance != null)
                {
                    PUT_NetSystem host = PUT_NetSystem.Instance;   // captured now, in case the world goes away mid-menu
                    AddLabel("Import from clients");
                    Add(new Option<bool>(
                        new List<bool> { false, true },
                        host.AllowClientImports,
                        new List<string> { "Host only", "Host and clients" }
                    )).OnChanged += delegate (object _, bool allow) {
                        host.SetImportPolicy(allow);
                    };
                }

                // Client side: what the host currently allows, read straight from the host's ImportPolicy
                // broadcasts (PUT_NetSystem.BroadcastImportPolicy).  null = it has never told us, which is
                // what a host running an older PlateUpTool looks like from here, so in that case nothing is
                // claimed and the host's own reply - including its refusal - is what the player sees.
                //
                // This line is written when the menu is built, so a host that flips its switch while this
                // menu is already open shows up the next time it is opened; the host repeats its broadcast
                // every couple of seconds, so it is never more than a couple of seconds out of date.
                if (!PUT_Net.IsLocalGame())
                {
                    if (PUT_Net.HostAllowsClientImports == true)
                    {
                        AddInfo("The host is currently allowing imports from clients.");
                    }
                    else if (PUT_Net.HostAllowsClientImports == false)
                    {
                        AddInfo("The host is only importing for itself - ask them to switch \"Import from clients\" on.");
                    }
                }

                New<SpacerElement>();
                AddButton("Capture diagnostic data", delegate {
                    DumpData();
                });
                // The one-off-per-release graphics dump (see PUT_GraphicDump): renders the
                // game's own 3D and top-down 2D item PNGs for the ids listed there, straight
                // into the 3D and 2D folders, so a new release's icons never have to be
                // requested from the dev team.  Behind ENABLE_DEBUG like the localhost/dev
                // export buttons above: it is a maintenance tool for the mod author, not
                // something a player should be finding in the pause menu.
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ENABLE_DEBUG")))
                {
                    AddButton("Dump item graphics (3D + 2D)", delegate {
                        DumpGraphics();
                    });
                }
                // Only ever shown to a remote client: the invisible view object that carries requests to
                // the host is created by the HOST's PlateUpTool, so having no object here means the host
                // is not running the mod and these buttons cannot do anything (PUT_Net explains why when
                // they are pressed).
                if (!PUT_Net.IsLocalGame() && PUT_NetView.Active == null) {
                    AddInfo("The host also needs PlateUpTool (and KitchenLib) installed and enabled for these to work.");
                } else if (!PUT_Net.IsLocalGame() && !PUT_Net.PayloadsAreBridged()) {
                    // The host's PlateUpTool is reachable, but this machine's own serialiser does not know
                    // PlateUpTool's payload types, so nothing we send would survive the trip.
                    AddInfo("This game also needs KitchenPlatePatch installed and enabled for PlateUpTool to talk to the host.");
                }
            } else {
                New<SpacerElement>();
                New<SpacerElement>();
                AddInfo(ErrorMessage);
            }

            AddButton("Back", delegate {
                PUT_Menu<MenuAction>.ErrorMessage = null;
                RequestPreviousMenu();
            });
            ResetPanel();

            PlateUpTool_Integration.TDbg("Set up menu...");
        }

        public void showError(string message) {
            ErrorMessage = message;
            setupMenu();
            Redraw();
        }


        void ExportToPUT(int option)
        {
            PlateUpTool_Integration.TDbg("Exporting to PlateUpTool...");
            try
            {
                // Host / single player: the export runs here and the browser opens here, as always.
                // Client: the request goes to the host, which answers with the design itself; this machine
                // turns that into a URL for the option picked above and opens it locally.
                PUT_Net.RequestExport(option);
                PlateUpTool_Integration.TDbg("Export requested.");
            }
            catch (Exception ex)
            {
                PlateUpTool_Integration.TError("Failed to export to PlateUpTool: " + ex.Message);
            }
        }
        void ImportFromPUT()
        {
            PlateUpTool_Integration.TDbg("Importing from clipboard into PlateUpTool...");
            try
            {
                // Host / single player: read this machine's clipboard and import here.
                // Client: read this machine's clipboard here, and only send the state string to the host.
                PUT_Net.RequestImport();
                PlateUpTool_Integration.TDbg("Import requested.");
            }
            catch (Exception ex)
            {
                PlateUpTool_Integration.TError("Failed to import into PlateUpTool: " + ex.Message);
            }
        }
        void DumpGraphics()
        {
            PlateUpTool_Integration.TDbg("Dumping item graphics...");
            try
            {
                // Rendering happens right here on the main thread - the menu callback already
                // is one - using the game's own snapshot pipeline (PUT_GraphicDump explains
                // why that is the only way to get byte-identical files).
                PUT_GraphicDump.Run();
                PlateUpTool_Integration.TDbg("DumpGraphics completed.");
            }
            catch (Exception ex)
            {
                PlateUpTool_Integration.TError("Failed to dump item graphics: " + ex.Message);
            }
        }
        void DumpData()
        {
            PlateUpTool_Integration.TDbg("Dumping game data to log...");
            try
            {
                // Reading the room out of the ECS only works where the room actually is, i.e. on the host.
                if (!PUT_Net.IsLocalGame())
                {
                    PUT_Menu.ShowMessage("Only the host can capture diagnostic data.");
                    return;
                }
                PUT_Exporter.RequestDump();
                PlateUpTool_Integration.TDbg("DumpData completed.");
            }
            catch (Exception ex)
            {
                PlateUpTool_Integration.TError("Failed to dump data: " + ex.Message);
            }
        }
    }

    // Not the menu itself: a doorway to it.  PUT_Menu is generic (KitchenLib's KLMenu<T> needs a type
    // argument), and the code with something to say - PUT_Net reacting to a client, PUT_Exporter half
    // way through an import stage machine - should not have to know which flavour is on screen.
    internal static class PUT_Menu
    {
        /// Print into whichever PlateUpTool menu is open right now.  Null-safe because most of what gets
        /// said happens on the host in answer to a client's request, when nobody's menu is open there;
        /// in that case it goes to the log instead, and PUT_Net forwards it to the client that asked.
        ///
        /// Everything shown here goes through SanitiseForDisplay first.  Most of it is text this mod wrote
        /// itself, but a reply notice is a string the HOST chose, and a menu is a place a player believes
        /// what they read: shortening it and stripping markup means it can only ever be plain words, never
        /// a wall of them and never something styled to look like part of the game.
        internal static void ShowMessage(string message)
        {
            message = SanitiseForDisplay(message);
            if (message == null) return;   // nothing readable in it (or nothing to say)
            PUT_Menu<MenuAction> menu = PUT_Menu<MenuAction>._this;
            if (menu == null)
            {
                PlateUpTool_Integration.TDbg("Menu message with no menu open: " + message);
                return;
            }
            try
            {
                menu.showError(message);
            }
            catch (Exception ex)
            {
                PlateUpTool_Integration.TWarn("Could not show a menu message (" + ex.Message + "): " + message);
            }
        }

        /// Make a string safe to put on screen: plain words, one line, and short.
        ///
        /// What comes off the wire is somebody else's text, and a menu is a place a player believes what
        /// they read, so three things are removed:
        ///   * '<' and '>' - the menu draws its labels through TextMeshPro, which reads <b>, <size=9000>,
        ///     <font=...> and so on as markup.  A message from another machine should never be able to
        ///     restyle the panel or impersonate another part of the game.
        ///   * control characters (tabs, newlines, zero bytes and friends) - they are how a message becomes
        ///     a wall, and nothing this mod says out loud needs them.
        ///   * everything past MaxMenuTextLength, so a hostile peer cannot fill the panel with a novel.
        ///
        /// Returns null when nothing readable is left, which ShowMessage treats as "say nothing".
        internal static string SanitiseForDisplay(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;

            System.Text.StringBuilder sb = new System.Text.StringBuilder(text.Length);
            foreach (char c in text)
            {
                if (c == '<' || c == '>' || c == '\0') continue;   // markup and invisible padding
                else if (char.IsControl(c)) sb.Append(' ');        // tabs / newlines as a plain space
                else sb.Append(c);
            }

            string clean = sb.ToString().Trim();
            if (clean.Length == 0) return null;
            if (clean.Length > PUT_Net.MaxMenuTextLength)
                clean = clean.Substring(0, PUT_Net.MaxMenuTextLength) + "...";
            return clean;
        }
    }
}